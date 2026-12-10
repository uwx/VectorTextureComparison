shader_type spatial;
// depth_prepass_alpha writes depth for the opaque part of the art. Without it a transparent material never
// writes depth, so faces of one mesh are painted in index order and far faces cover near ones.
render_mode blend_mix, cull_disabled, depth_prepass_alpha;

#define PS1_DEFAULT_LIGHTING
#include "res://Shaders/ps1.gdshaderinc"

// These textures contain linear, non-sRGB data; fallback and gradient ramps are premultiplied.
uniform sampler2D fields : filter_linear, repeat_disable;
uniform sampler2D entries : filter_nearest, repeat_disable;
uniform sampler2D colours : filter_nearest, repeat_disable;
uniform sampler2D fallback_tex : filter_linear_mipmap, repeat_enable;
// gradient_params: two RGBAF texels per shape (matrix, then translation/spread/ramp row).
// gradient_ramps: 256 linear premultiplied RGBA8 texels per gradient row.
uniform sampler2D gradient_params : filter_nearest, repeat_disable;
uniform sampler2D gradient_ramps : filter_nearest, repeat_disable;
uniform int atlas_columns = 8;
uniform bool raster_only = false;
// Match StandardMaterial3D's UV1 transform; set these to the material being replaced.
uniform vec3 uv1_scale = vec3(1.0);
uniform vec3 uv1_offset = vec3(0.0);
uniform bool double_sided = false;

// World-space, fixed equirectangular panorama, masked to the original body-paint colour.
uniform sampler2D reflection_tex : source_color, filter_linear, repeat_enable;
// Premultiplied reflected paint RGB and reflectivity, filtered before sampling.
uniform sampler2D fallback_reflection : filter_linear_mipmap, repeat_enable;
uniform bool reflection_enabled = false;
uniform float reflection_strength : hint_range(0.0, 1.0) = 0.38;
uniform vec4 reflection_mask_color : source_color = vec4(0.0, 0.07451, 0.49804, 1.0);
uniform float reflection_mask_tolerance : hint_range(0.001, 1.0) = 0.12;
uniform float reflection_strength_2 : hint_range(0.0, 1.0) = 0.0;
uniform vec4 reflection_mask_color_2 : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform float reflection_mask_tolerance_2 : hint_range(0.001, 1.0) = 0.12;
uniform float reflection_strength_3 : hint_range(0.0, 1.0) = 0.0;
uniform vec4 reflection_mask_color_3 : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform float reflection_mask_tolerance_3 : hint_range(0.001, 1.0) = 0.12;
uniform float reflection_strength_4 : hint_range(0.0, 1.0) = 0.0;
uniform vec4 reflection_mask_color_4 : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform float reflection_mask_tolerance_4 : hint_range(0.001, 1.0) = 0.12;

float reflection_mask(vec3 color, vec3 target, float tolerance, float strength) {
	return strength * (1.0 - smoothstep(tolerance * 0.5, tolerance, distance(color, target)));
}

float paint_reflection(vec3 color) {
	float amount = reflection_mask(color, reflection_mask_color.rgb, reflection_mask_tolerance, reflection_strength);
	amount = max(amount, reflection_mask(color, reflection_mask_color_2.rgb, reflection_mask_tolerance_2, reflection_strength_2));
	amount = max(amount, reflection_mask(color, reflection_mask_color_3.rgb, reflection_mask_tolerance_3, reflection_strength_3));
	return max(amount, reflection_mask(color, reflection_mask_color_4.rgb, reflection_mask_tolerance_4, reflection_strength_4));
}

varying vec3 v_reflection;
varying vec3 a_reflection;

varying vec3 a_uv;

vec4 gradient_colour(vec2 uv, int shape, int type) {
	vec4 matrix = texelFetch(gradient_params, ivec2(0, shape), 0);
	vec4 params = texelFetch(gradient_params, ivec2(1, shape), 0);
	vec2 gs = vec2(matrix.x * uv.x + matrix.z * uv.y + params.x,
				   matrix.y * uv.x + matrix.w * uv.y + params.y);
	// As in RAVG, radial focal points are ignored.
	float t = type == 2 ? length(gs) : gs.y;
	int spread = int(params.z);
	if (spread == 2) {
		t = fract(t);
	} else if (spread == 1) {
		float f = fract(t * 0.5);
		t = f <= 0.5 ? f * 2.0 : 2.0 - f * 2.0;
	} else {
		t = clamp(t, 0.0, 1.0);
	}
	float f = clamp(t, 0.0, 1.0) * 255.0;
	int i0 = int(floor(f));
	int i1 = min(i0 + 1, 255);
	int row = int(params.w);
	return mix(texelFetch(gradient_ramps, ivec2(i0, row), 0),
			   texelFetch(gradient_ramps, ivec2(i1, row), 0), f - float(i0));
}

void vertex() {
	vec4 clip = ps1_snap(PROJECTION_MATRIX * (MODELVIEW_MATRIX * vec4(VERTEX, 1.0)),
		VIEWPORT_SIZE, PROJECTION_MATRIX);
	POSITION = clip;
	ps1_w = clip.w;
	a_uv = vec3(UV, 0.0) * clip.w;
	vec3 view_pos = (MODELVIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vec3 view_normal = normalize(MODELVIEW_NORMAL_MATRIX * NORMAL);
	v_reflection = mat3(INV_VIEW_MATRIX) * reflect(normalize(view_pos), view_normal);
	a_reflection = v_reflection * clip.w;
}

void fragment() {
	if (!double_sided && !FRONT_FACING) {
		discard;
	}
	vec2 uv = ps1_resolve(vec3(UV, 0.0), a_uv, ps1_w).xy * uv1_scale.xy + uv1_offset.xy;
	// Derivatives must be evaluated before the varying layer loop.
	vec2 uv_dx = dFdx(uv);
	vec2 uv_dy = dFdy(uv);
	vec2 uv_width = abs(uv_dx) + abs(uv_dy);
	int grid = textureSize(entries, 0).y;
	float resolution = float(grid) * 32.0;
	float footprint = max(uv_width.x, uv_width.y) * resolution;
	vec2 screen_tex_size = vec2(1.0) / max(uv_width, vec2(0.000001));
	float screen_px_range = max(0.5 * dot(vec2(8.0 / resolution), screen_tex_size), 1.0);

	// Repeat like StandardMaterial3D, including negative UVs. Keep derivatives from the
	// unwrapped coordinates so the repeat seam does not select an overly coarse mip.
	vec2 safe_uv = fract(uv);
	vec4 result = vec4(0.0);
	vec4 reflected_paint = vec4(0.0);
	if (raster_only || footprint >= 5.0) {
		result = textureGrad(fallback_tex, uv, uv_dx, uv_dy);
		if (reflection_enabled) reflected_paint = textureGrad(fallback_reflection, uv, uv_dx, uv_dy);
	} else {
		vec2 grid_pos = safe_uv * float(grid);
		ivec2 tile = min(ivec2(floor(grid_pos)), ivec2(grid - 1));
		// safe_uv is in [0, 1), including at integer repeat boundaries.
		vec2 local_pos = clamp(grid_pos - vec2(tile), vec2(0.0), vec2(1.0));
		vec2 atlas_size = vec2(textureSize(fields, 0));
		// A composed run is a whole-canvas backdrop followed by disjoint cut masks over it. Those layers
		// composite as backdrop*(1 - sum(cuts)) + sum(cut colours): at a boundary the backdrop and the cut
		// both give partial coverage, and summing beats source-over's multiplication (which produced 0.75
		// instead of 1). Layers of an uncomposed run keep source-over. Byte 3 bit 2 flags a composed mask;
		// the run's first such layer is its backdrop.
		vec3 backdrop = vec3(0.0);
		float backdrop_alpha = 0.0;
		vec4 cuts = vec4(0.0);
		vec4 reflected_backdrop = vec4(0.0);
		vec4 reflected_cuts = vec4(0.0);
		float cut_coverage = 0.0;
		bool in_composed_run = false;
		// Capacity per tile is a compile-time constant because the loop bound must be one. Keep it equal to
		// TiledLivery.MaxLayers; only the occupied slots are read (the loop stops at the first empty one).
		for (int layer = 0; layer < 32; layer++) {
			vec4 entry = texelFetch(entries, ivec2(tile.x * 32 + layer, tile.y), 0);
			ivec4 bytes = ivec4(floor(entry * 255.0 + 0.5));
			int slot_plus_one = bytes.r + 256 * bytes.g;
			if (slot_plus_one == 0) {
				break;
			}
			int slot = slot_plus_one - 1;
			ivec2 cell = ivec2(slot % atlas_columns, slot / atlas_columns);
			vec2 field_texel = vec2(cell) * 40.0 + local_pos * 32.0 + vec2(4.0);
			vec3 distance;
			if (footprint < 0.25) {
				// Magnified more than four screen pixels per texel: hardware bilinear weights have only 8
				// fractional bits, which moves a sharp edge in visible steps of 1/256 of a texel. Interpolate
				// in 32-bit float instead.
				vec2 p = field_texel - 0.5;
				ivec2 i = ivec2(floor(p));
				vec2 f = p - vec2(i);
				vec3 a = texelFetch(fields, i, 0).rgb;
				vec3 b = texelFetch(fields, i + ivec2(1, 0), 0).rgb;
				vec3 c = texelFetch(fields, i + ivec2(0, 1), 0).rgb;
				vec3 d = texelFetch(fields, i + ivec2(1, 1), 0).rgb;
				distance = mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
			} else {
				distance = textureLod(fields, field_texel / atlas_size, 0.0).rgb;
			}
			float median_distance = max(min(distance.r, distance.g), min(max(distance.r, distance.g), distance.b));
			float coverage = clamp((median_distance - 0.5) * screen_px_range + 0.5, 0.0, 1.0);
			// Byte 3 packs the paint kind in bits 0-1 and an import-time composed-mask flag in bit 2.
			int paint_kind = bytes.a & 3;
			bool composed = (bytes.a & 4) != 0;
			vec4 source;
			if (paint_kind == 0) {
				vec4 colour = texelFetch(colours, ivec2(bytes.b, 0), 0);
				float alpha = colour.a * coverage;
				source = vec4(colour.rgb * alpha, alpha);
			} else {
				source = gradient_colour(safe_uv, bytes.b, paint_kind) * coverage;
			}
			vec4 reflected_source = vec4(0.0);
			if (reflection_enabled && source.a > 0.0) {
				reflected_source = source * paint_reflection(source.rgb / source.a);
			}
			if (composed) {
				if (!in_composed_run) {
					// The run opens with its backdrop, which covers the canvas and so is in every tile.
					in_composed_run = true;
					backdrop = source.rgb;
					backdrop_alpha = source.a;
					reflected_backdrop = reflected_source;
				} else {
					cuts += source;
					reflected_cuts += reflected_source;
					cut_coverage += source.a;
				}
			} else {
				// A painter-order layer: flush any composed run beneath it, then composite normally.
				if (in_composed_run) {
					result = result + cuts + vec4(backdrop, backdrop_alpha) * max(1.0 - cut_coverage, 0.0);
					reflected_paint += reflected_cuts + reflected_backdrop * max(1.0 - cut_coverage, 0.0);
					in_composed_run = false;
					cuts = vec4(0.0);
					reflected_cuts = vec4(0.0);
					cut_coverage = 0.0;
				}
				result = source + result * (1.0 - source.a);
				reflected_paint = reflected_source + reflected_paint * (1.0 - source.a);
			}
		}
		if (in_composed_run) {
			result = result + cuts + vec4(backdrop, backdrop_alpha) * max(1.0 - cut_coverage, 0.0);
			reflected_paint += reflected_cuts + reflected_backdrop * max(1.0 - cut_coverage, 0.0);
		}
		if (footprint > 3.0) {
			vec4 raster = textureGrad(fallback_tex, uv, uv_dx, uv_dy);
			result = mix(result, raster, smoothstep(3.0, 5.0, footprint));
			if (reflection_enabled) {
				vec4 raster_reflection = textureGrad(fallback_reflection, uv, uv_dx, uv_dy);
				reflected_paint = mix(reflected_paint, raster_reflection, smoothstep(3.0, 5.0, footprint));
			}
		}
	}
	// Replace only the paint contribution that matched a mask, not the filtered mixture around it.
	vec3 albedo = result.rgb;
	if (reflection_enabled && reflected_paint.a > 0.0) {
		vec3 reflected = normalize(ps1_resolve(v_reflection, a_reflection, ps1_w));
		vec2 env_uv = vec2(atan(reflected.z, reflected.x) / TAU + 0.5,
			0.5 - asin(clamp(reflected.y, -1.0, 1.0)) / PI);
		// Wrap longitude, but keep the sky and ground poles from filtering into each other.
		float half_texel_y = 0.5 / float(textureSize(reflection_tex, 0).y);
		env_uv.y = clamp(env_uv.y, half_texel_y, 1.0 - half_texel_y);
		albedo = albedo - reflected_paint.rgb + texture(reflection_tex, env_uv).rgb * reflected_paint.a;
	}
	albedo = result.a > 0.0 ? albedo / result.a : vec3(0.0);
	ALBEDO = albedo;
	ALPHA = result.a;
}
