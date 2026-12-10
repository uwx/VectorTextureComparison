#include "res://Shaders/ps1.gdshaderinc"

uniform sampler2D cells : filter_nearest, repeat_disable;
uniform sampler2D programs : filter_nearest, repeat_disable;
uniform sampler2D ramp_tex : filter_linear, repeat_disable;
uniform vec2 domain;
uniform float halo;
uniform vec4 tint : source_color = vec4(1.0);
uniform float opacity : hint_range(0.0, 1.0) = 1.0;
varying vec3 affine_uv;

bool above_parabola(vec2 q, vec2 u_axis, vec2 v_axis) {
	float u = dot(q, u_axis);
	float v = dot(q, v_axis);
	return v >= u * u;
}

float spread_coordinate(float t, int spread) {
	if (spread == 2) t = fract(t);
	else if (spread == 1) t = 1.0 - abs(2.0 * fract(0.5 * t) - 1.0);
	return clamp(t, 0.0, 1.0);
}

vec4 gradient(float t, int row) {
	vec2 size = vec2(textureSize(ramp_tex, 0));
	return textureLod(ramp_tex, vec2(clamp(t, 0.0, 1.0) * 255.0 + 0.5, float(row) + 0.5) / size, 0.0);
}

// Projecting a box pixel onto a line normal convolves two uniform distributions.
float box_coverage(float side, float dx, float dy) {
	float a = max(max(abs(dx), abs(dy)), 1e-12);
	float b = min(abs(dx), abs(dy));
	float tail = max(0.5 * (a + b) - abs(side), 0.0);
	float c = abs(side) <= 0.5 * (a - b) ? 0.5 - abs(side) / a : tail * tail / max(2.0 * a * b, 1e-24);
	return side >= 0.0 ? 1.0 - c : c;
}

// Average fract(t) over the projected pixel. A footprint spanning one discontinuity
// only needs the area on its far side. Wider footprints use periodic antiderivatives.
float repeat_primitive(float t) {
	float f = fract(t);
	return f * (f - 1.0) * (f - 0.5) / 6.0;
}

float repeat_average(float t, vec2 rate) {
	t = fract(t);
	float a = max(abs(rate.x), abs(rate.y)), b = min(abs(rate.x), abs(rate.y));
	float radius = 0.5 * (a + b);
	if (radius <= 0.5) {
		float lower = floor(t - radius), seam = floor(t + radius);
		if (lower == seam) return t;
		return clamp(t - lower - box_coverage(t - seam, a, b), 0.0, 1.0);
	}
	// Avoid cancellation in the second difference as the projected pixel approaches a line.
	if (b < 0.0001) {
		float lo = fract(t - a * 0.5), hi = fract(t + a * 0.5);
		return 0.5 + 0.5 * (hi-lo) * (hi+lo-1.0) / a;
	}
	float inner = 0.5 * (a - b);
	return clamp(0.5 + (repeat_primitive(t + radius) + repeat_primitive(t - radius)
		- repeat_primitive(t + inner) - repeat_primitive(t - inner)) / (a*b), 0.0, 1.0);
}

void vertex() {
	vec4 clip = ps1_snap(PROJECTION_MATRIX * (MODELVIEW_MATRIX * vec4(VERTEX, 1.0)), VIEWPORT_SIZE, PROJECTION_MATRIX);
	POSITION = clip;
	ps1_w = clip.w;
	affine_uv = vec3(UV, 0.0) * clip.w;
}
