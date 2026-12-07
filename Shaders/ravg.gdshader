shader_type spatial;
// The stream already contains final colours, so the surface is not lit: ALBEDO is the answer. The
// premultiplied blend matches RavgCpuEvaluate's premultiplied compositing.
render_mode unshaded, blend_premul_alpha;

// Random-access vector graphics (Nehab & Hoppe 2008), evaluated per pixel from a cell stream.
//
// The drawing is a lattice of cells; each cell holds a stream of the layers that reach it, in
// cell-local coordinates. This shader parses that stream once per pixel: it recomputes the winding
// number and the distance to the nearest path segment, maps both to screen space through the
// inverse Jacobian, prefilters with the paper's parabolic kernel, and composites the layers.
//
// Everything a pixel needs is in the cell it lands in, so the cost tracks the local complexity
// instead of the drawing's. Segments are stored unclipped, so the distance is exact inside the cell;
// interior classification is exact because the encoder folded the rest of the path into
// crossing-only verticals on the cell's right edge.
//
// See Ravg/RavgEncoder.cs for the stream grammar. The uniform names are that contract, and
// Ravg/RavgCpuEvaluate.cs mirrors this code.

#include "res://Shaders/ps1.gdshaderinc"

// One 32-bit float word per texel, little-endian: R is the least significant byte.
uniform sampler2D cell_stream : filter_nearest, repeat_disable;
// Per cell: the 24-bit start word, in R/G/B.
uniform sampler2D indirection : filter_nearest, repeat_disable;
// 256 wide, one row per gradient, premultiplied linear colour.
uniform sampler2D ramp_tex : filter_nearest, repeat_disable;

uniform ivec2 stream_size;
uniform ivec2 cell_grid;
uniform float cell_size = 0.0625;
uniform float overlap = 0.15;
uniform vec2 domain = vec2(1.0);
uniform int sample_limit = 8;
uniform vec4 tint : source_color = vec4(1.0);
uniform float opacity : hint_range(0.0, 1.0) = 1.0;

#define RAVG_MAX_SAMPLES 8
#define RAVG_MAX_LAYERS 32
#define RAVG_MAX_SEGMENTS 64

#define LAYER_LAST 1
#define LAYER_FILL 2
#define LAYER_STROKE 4
#define LAYER_FILL_GRADIENT 8
#define LAYER_STROKE_GRADIENT 16
#define LAYER_EVENODD 32
#define LAYER_FULL 64

#define CELL_CONTENT 8
#define CELL_SAMPLE4 1
#define CELL_SAMPLE8 2
#define CELL_UNIFORM 4

#define SEG_LINE 0
#define SEG_QUAD 1
#define SEG_CROSSING 2

// The paper's P(1,4,2)/8 pattern, in pixels, spanning the pixel's [-0.5, 0.5] footprint.
const vec2 RAVG_P8[8] = vec2[8](
	vec2(-0.4375, -0.0625), vec2(0.0625, -0.4375), vec2(0.3125, 0.1875), vec2(-0.1875, 0.3125),
	vec2(-0.1875, -0.3125), vec2(0.3125, -0.1875), vec2(0.0625, 0.4375), vec2(-0.4375, 0.0625));

varying vec3 v_uv;
varying vec3 a_uv;

float ravg_word(int index) {
	int y = index / stream_size.x;
	vec4 b = texelFetch(cell_stream, ivec2(index - y * stream_size.x, y), 0);
	uvec4 bytes = uvec4(round(b * 255.0));
	return uintBitsToFloat(bytes.r | (bytes.g << uint(8)) | (bytes.b << uint(16)) | (bytes.a << uint(24)));
}

vec4 ravg_ramp(int row, float t) {
	float f = clamp(t, 0.0, 1.0) * 255.0;
	int i0 = int(floor(f));
	int i1 = min(i0 + 1, 255);
	return mix(texelFetch(ramp_tex, ivec2(i0, row), 0), texelFetch(ramp_tex, ivec2(i1, row), 0), f - float(i0));
}

float ravg_det(vec2 a, vec2 b) { return a.x * b.y - b.x * a.y; }

// The paper's approximate distance to a quadratic (Fig. 6b): p is the origin, so the points have
// already been translated. Returns p - closest, i.e. the negation of the closest point.
vec2 ravg_quad_distance(vec2 b0, vec2 b1, vec2 b2) {
	float a = ravg_det(b0, b2), b = 2.0 * ravg_det(b1, b0), d = 2.0 * ravg_det(b2, b1);
	float f = b * d - a * a;
	vec2 d21 = b2 - b1, d10 = b1 - b0, d20 = b2 - b0;
	vec2 gf = 2.0 * (b * d21 + d * d10 + a * d20);
	gf = vec2(gf.y, -gf.x);
	vec2 pp = -f * gf / max(dot(gf, gf), 1e-20);
	vec2 d0p = b0 - pp;
	float ap = ravg_det(d0p, d20), bp = 2.0 * ravg_det(d10, d0p);
	// The denominator is 4 * area(b0,b1,b2), so it carries the curve's orientation and must not be
	// forced positive. Collinear triples have no area; the encoder turns those into lines.
	float den = 2.0 * a + b + d;
	float t = clamp(abs(den) <= 1e-12 ? 0.0 : (ap + bp) / den, 0.0, 1.0);
	return -mix(mix(b0, b1, t), mix(b1, b2, t), t);
}

// Distance to a line segment with p at the origin; returns p - closest.
vec2 ravg_line_distance(vec2 a, vec2 b) {
	vec2 d = b - a;
	float len2 = dot(d, d);
	float t = len2 <= 1e-20 ? 0.0 : clamp(-dot(a, d) / len2, 0.0, 1.0);
	return -(a + d * t);
}

// One +x ray crossing count, in cell-local coordinates, including the cell's right edge.
// The encoder folds crossings strictly beyond it into correction verticals. Half-open in y,
// so a vertex shared by two segments counts once.
int ravg_line_winding(vec2 a, vec2 b, vec2 q) {
	if ((a.y <= q.y) == (b.y <= q.y)) return 0;
	float x = a.x + (q.y - a.y) * (b.x - a.x) / (b.y - a.y);
	if (x <= q.x || x > 1.0) return 0;
	return b.y > a.y ? 1 : -1;
}

int ravg_quad_winding(vec2 a, vec2 b, vec2 c, vec2 q) {
	float ra = a.y - 2.0 * b.y + c.y;
	float rb = 2.0 * (b.y - a.y);
	float rc = a.y - q.y;
	int winding = 0;

	if (abs(ra) < 1e-7) {
		if (abs(rb) <= 1e-12) return 0;
		float t = -rc / rb;
		if (t < 0.0 || t >= 1.0) return 0;
		vec2 p = mix(mix(a, b, t), mix(b, c, t), t);
		if (p.x <= q.x || p.x > 1.0) return 0;
		return rb > 0.0 ? 1 : -1;
	}

	float disc = rb * rb - 4.0 * ra * rc;
	if (disc < 0.0) return 0;
	float root = sqrt(disc);
	for (int i = 0; i < 2; i++) {
		float t = (i == 0 ? -rb - root : -rb + root) / (2.0 * ra);
		if (t < 0.0 || t >= 1.0) continue;
		vec2 p = mix(mix(a, b, t), mix(b, c, t), t);
		if (p.x <= q.x || p.x > 1.0) continue;
		float dy = 2.0 * mix(b.y - a.y, c.y - b.y, t);
		if (abs(dy) > 1e-12) winding += dy > 0.0 ? 1 : -1;
	}
	return winding;
}

float ravg_wrap(float t, int spread) {
	if (spread == 2) return fract(t);
	if (spread == 1) {
		float f = fract(t * 0.5);
		return f <= 0.5 ? f * 2.0 : 2.0 - f * 2.0;
	}
	return clamp(t, 0.0, 1.0);
}

vec2 ravg_gradient_point(vec2 g, float m00, float m10, float m01, float m11, float tx, float ty) {
	return vec2(m00 * g.x + m01 * g.y + tx, m10 * g.x + m11 * g.y + ty);
}

void vertex() {
	vec4 clip = ps1_snap(PROJECTION_MATRIX * (MODELVIEW_MATRIX * vec4(VERTEX, 1.0)),
		VIEWPORT_SIZE, PROJECTION_MATRIX);
	POSITION = clip;
	ps1_w = clip.w;
	v_uv = vec3(UV, 0.0);
	a_uv = v_uv * clip.w;
}

void fragment() {
	// Clamp rather than discard: a closed surface (a sphere) has a UV seam where the interpolated uv
	// crosses 0/1 by a hair, and discarding those pixels punches a hairline crack down the seam.
	// Clamping is what an un-repeated texture does anyway.
	vec2 uv = clamp(ps1_resolve(v_uv, a_uv, ps1_w).xy, 0.0, 1.0);

	vec2 g = uv * domain;
	ivec2 cell = clamp(ivec2(floor(g / cell_size)), ivec2(0), cell_grid - 1);

	float margin = cell_size * overlap;
	float stride = cell_size + 2.0 * margin;
	vec2 origin = vec2(cell) * cell_size - margin;
	vec2 q = (g - origin) / stride;

	// Screen-space differentials of the geometry coordinate; columns are d/dx and d/dy.
	mat2 jg = mat2(dFdx(g), dFdy(g));
	mat2 jq = jg / stride;

	vec4 cellWord = texelFetch(indirection, cell, 0);
	uvec3 cellBytes = uvec3(round(cellWord.rgb * 255.0));
	int start = int(cellBytes.r) | (int(cellBytes.g) << 8) | (int(cellBytes.b) << 16);

	float header = ravg_word(start);
	int headerBits = int(header);

	// GDShader has no early return in fragment(), so the three cell kinds share one body.
	vec4 total = vec4(0.0);
	int samples = 0;
	if (headerBits == CELL_UNIFORM) {
		total = vec4(ravg_word(start + 1), ravg_word(start + 2), ravg_word(start + 3), ravg_word(start + 4));
		samples = 1;
	} else if ((headerBits & CELL_CONTENT) == 0) {
		samples = 1;
	} else {
		samples = (headerBits & CELL_SAMPLE8) != 0 ? 8 : ((headerBits & CELL_SAMPLE4) != 0 ? 4 : 1);
	}

	if (samples > 0 && headerBits != CELL_UNIFORM && (headerBits & CELL_CONTENT) != 0) {
	samples = min(min(samples, sample_limit), RAVG_MAX_SAMPLES);
	float invSamples = 1.0 / float(samples);
	// Each sample covers 1/k of the pixel, so its prefilter kernel is 1/sqrt(k) pixels wide.
	float sampleGrow = sqrt(float(samples));

	vec4 acc[RAVG_MAX_SAMPLES];
	vec2 sampleQ[RAVG_MAX_SAMPLES];
	vec2 sampleG[RAVG_MAX_SAMPLES];
	for (int s = 0; s < samples; s++) {
		// One sample sits at the pixel centre; the P8 pattern is for k > 1.
		vec2 offset = samples > 1 ? RAVG_P8[s] : vec2(0.0);
		acc[s] = vec4(0.0);
		sampleQ[s] = q + jq * offset;
		sampleG[s] = g + jg * offset;
	}

	int cursor = start + 1;
	for (int layer = 0; layer < RAVG_MAX_LAYERS; layer++) {
		int flags = int(ravg_word(cursor++));
		if (flags == 0) break;

		bool fill = (flags & LAYER_FILL) != 0;
		bool stroke = (flags & LAYER_STROKE) != 0;
		bool evenOdd = (flags & LAYER_EVENODD) != 0;
		bool full = (flags & LAYER_FULL) != 0;
		int segments = int(ravg_word(cursor++));

		vec4 fillColour = vec4(0.0);
		vec4 strokeColour = vec4(0.0);
		float halfWidth = 0.0;
		int fillType = 0, fillRow = 0, fillSpread = 0;
		float fm00 = 0.0, fm10 = 0.0, fm01 = 0.0, fm11 = 0.0, ftx = 0.0, fty = 0.0;
		int strokeType = 0, strokeRow = 0, strokeSpread = 0;
		float sm00 = 0.0, sm10 = 0.0, sm01 = 0.0, sm11 = 0.0, stx = 0.0, sty = 0.0;

		if (fill && (flags & LAYER_FILL_GRADIENT) == 0) {
			fillColour = vec4(ravg_word(cursor), ravg_word(cursor + 1), ravg_word(cursor + 2), ravg_word(cursor + 3));
			cursor += 4;
		}
		if (stroke) halfWidth = ravg_word(cursor++);
		if (stroke && (flags & LAYER_STROKE_GRADIENT) == 0) {
			strokeColour = vec4(ravg_word(cursor), ravg_word(cursor + 1), ravg_word(cursor + 2), ravg_word(cursor + 3));
			cursor += 4;
		}
		if ((flags & LAYER_FILL_GRADIENT) != 0) {
			fillType = int(ravg_word(cursor));
			fillRow = int(ravg_word(cursor + 1));
			fillSpread = int(ravg_word(cursor + 2));
			fm00 = ravg_word(cursor + 3); fm10 = ravg_word(cursor + 4);
			fm01 = ravg_word(cursor + 5); fm11 = ravg_word(cursor + 6);
			ftx = ravg_word(cursor + 7); fty = ravg_word(cursor + 8);
			cursor += 9;
		}
		if ((flags & LAYER_STROKE_GRADIENT) != 0) {
			strokeType = int(ravg_word(cursor));
			strokeRow = int(ravg_word(cursor + 1));
			strokeSpread = int(ravg_word(cursor + 2));
			sm00 = ravg_word(cursor + 3); sm10 = ravg_word(cursor + 4);
			sm01 = ravg_word(cursor + 5); sm11 = ravg_word(cursor + 6);
			stx = ravg_word(cursor + 7); sty = ravg_word(cursor + 8);
			cursor += 9;
		}

		int winding[RAVG_MAX_SAMPLES];
		vec2 nearest[RAVG_MAX_SAMPLES];
		for (int s = 0; s < samples; s++) {
			winding[s] = 0;
			nearest[s] = vec2(1e9, 0.0);
		}

		for (int i = 0; i < RAVG_MAX_SEGMENTS; i++) {
			if (i >= segments) break;

			int kind = int(ravg_word(cursor));
			vec2 a = vec2(ravg_word(cursor + 1), ravg_word(cursor + 2));
			vec2 b = vec2(ravg_word(cursor + 3), ravg_word(cursor + 4));
			vec2 c = vec2(ravg_word(cursor + 5), ravg_word(cursor + 6));
			cursor += 7;

			for (int s = 0; s < samples; s++) {
				vec2 p = sampleQ[s];
				// Winding is a property of the cell, so it is tested in local coordinates; distance is
				// a property of the sample, so the paper's form is used with the sample at the origin.
				if (kind == SEG_QUAD) {
					winding[s] += ravg_quad_winding(a, b, c, p);
					vec2 v = ravg_quad_distance(a - p, b - p, c - p);
					if (dot(v, v) < dot(nearest[s], nearest[s])) nearest[s] = v;
				} else {
					winding[s] += ravg_line_winding(a, b, p);
					if (kind != SEG_CROSSING) {
						vec2 v = ravg_line_distance(a - p, b - p);
						if (dot(v, v) < dot(nearest[s], nearest[s])) nearest[s] = v;
					}
				}
			}
		}

		for (int s = 0; s < samples; s++) {
			vec2 v = nearest[s];
			float len = length(v);
			vec2 unit = len > 1e-9 ? v / len : vec2(1.0, 0.0);

			// Pixels per geometry unit along the half-space's normal. jg maps screen -> geometry, so
			// jg^T * unit is how fast the coordinate runs per pixel perpendicular to the edge.
			float grad = max(length(vec2(dot(jg[0], unit), dot(jg[1], unit))), 1e-12);
			float perUnit = sampleGrow / grad;
			float distancePx = len * stride * perUnit;
			float widthPx = halfWidth * perUnit;

			bool inside = evenOdd ? (winding[s] & 1) != 0 : winding[s] != 0;
			// The prefilter kernel is 0 at the outside edge of the transition and 1 inside it, so the
			// signed distance is positive inside.
			float signedPx = inside ? distancePx : -distancePx;

			if (fill) {
				float coverage = full ? 1.0 : smoothstep(-1.0, 1.0, signedPx);
				vec4 colour = fillColour;
				if ((flags & LAYER_FILL_GRADIENT) != 0) {
					vec2 gs = ravg_gradient_point(sampleG[s], fm00, fm10, fm01, fm11, ftx, fty);
					float t = fillType == 1 ? length(gs) : gs.y;
					colour = ravg_ramp(fillRow, ravg_wrap(t, fillSpread));
				}
				float alpha = colour.a * coverage;
				acc[s] = vec4(colour.rgb * coverage, alpha) + acc[s] * (1.0 - alpha);
			}

			if (stroke) {
				float coverage = smoothstep(-1.0, 1.0, distancePx + widthPx)
					- smoothstep(-1.0, 1.0, distancePx - widthPx);
				vec4 colour = strokeColour;
				if ((flags & LAYER_STROKE_GRADIENT) != 0) {
					vec2 gs = ravg_gradient_point(sampleG[s], sm00, sm10, sm01, sm11, stx, sty);
					float t = strokeType == 1 ? length(gs) : gs.y;
					colour = ravg_ramp(strokeRow, ravg_wrap(t, strokeSpread));
				}
				float alpha = colour.a * coverage;
				acc[s] = vec4(colour.rgb * coverage, alpha) + acc[s] * (1.0 - alpha);
			}
		}

		if ((flags & LAYER_LAST) != 0) break;
	}

	for (int s = 0; s < samples; s++) total += acc[s];
	total *= invSamples;
	}

	ALBEDO = total.rgb * tint.rgb * tint.a * opacity;
	ALPHA = total.a * tint.a * opacity;
}
