shader_type spatial;
render_mode unshaded, blend_premul_alpha;

#include "res://Shaders/ps1.gdshaderinc"

// These textures contain linear, non-sRGB data; fallback and gradient ramps are premultiplied.
uniform sampler2D fields : filter_linear, repeat_disable;
uniform sampler2D entries : filter_nearest, repeat_disable;
uniform sampler2D colours : filter_nearest, repeat_disable;
uniform sampler2D fallback_tex : filter_linear_mipmap, repeat_disable;
// gradient_params: two RGBAF texels per shape (matrix, then translation/spread/ramp row).
// gradient_ramps: 256 linear premultiplied RGBA8 texels per gradient row.
uniform sampler2D gradient_params : filter_nearest, repeat_disable;
uniform sampler2D gradient_ramps : filter_nearest, repeat_disable;
uniform int atlas_columns = 8;
uniform bool raster_only = false;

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
}

void fragment() {
    vec2 uv = ps1_resolve(vec3(UV, 0.0), a_uv, ps1_w).xy;
    // Derivatives must be evaluated before discard and the varying layer loop.
    vec2 uv_dx = dFdx(uv);
    vec2 uv_dy = dFdy(uv);
    vec2 uv_width = abs(uv_dx) + abs(uv_dy);
    float footprint = max(uv_width.x, uv_width.y) * 128.0;
    vec2 screen_tex_size = vec2(1.0) / max(uv_width, vec2(0.000001));
    float screen_px_range = max(0.5 * dot(vec2(8.0 / 128.0), screen_tex_size), 1.0);

    if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0)))) {
        discard;
    }

    vec2 safe_uv = clamp(uv, vec2(0.0), vec2(1.0));
    vec4 result = vec4(0.0);
    if (raster_only || footprint >= 5.0) {
        result = textureGrad(fallback_tex, safe_uv, uv_dx, uv_dy);
    } else {
        vec2 grid_pos = safe_uv * 4.0;
        ivec2 tile = min(ivec2(floor(grid_pos)), ivec2(3));
        // Unlike fract(), subtraction preserves the right and bottom edges at UV == 1.
        vec2 local_pos = clamp(grid_pos - vec2(tile), vec2(0.0), vec2(1.0));
        vec2 atlas_size = vec2(textureSize(fields, 0));
        for (int layer = 0; layer < 8; layer++) {
            vec4 entry = texelFetch(entries, ivec2(tile.x * 8 + layer, tile.y), 0);
            ivec4 bytes = ivec4(floor(entry * 255.0 + 0.5));
            int slot_plus_one = bytes.r + 256 * bytes.g;
            if (slot_plus_one == 0) {
                break;
            }
            int slot = slot_plus_one - 1;
            ivec2 cell = ivec2(slot % atlas_columns, slot / atlas_columns);
            vec2 field_uv = (vec2(cell) * 40.0 + local_pos * 32.0 + vec2(4.0)) / atlas_size;
            vec3 distance = textureLod(fields, field_uv, 0.0).rgb;
            float median_distance = max(min(distance.r, distance.g), min(max(distance.r, distance.g), distance.b));
            float coverage = clamp((median_distance - 0.5) * screen_px_range + 0.5, 0.0, 1.0);
            vec4 source;
            if (bytes.a == 0) {
                vec4 colour = texelFetch(colours, ivec2(bytes.b, 0), 0);
                float alpha = colour.a * coverage;
                source = vec4(colour.rgb * alpha, alpha);
            } else {
                source = gradient_colour(safe_uv, bytes.b, bytes.a) * coverage;
            }
            result = source + result * (1.0 - source.a);
        }
        if (footprint > 3.0) {
            vec4 raster = textureGrad(fallback_tex, safe_uv, uv_dx, uv_dy);
            result = mix(result, raster, smoothstep(3.0, 5.0, footprint));
        }
    }
    ALBEDO = result.rgb;
    ALPHA = result.a;
}
