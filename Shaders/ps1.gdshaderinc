// PS1 look, shared by every spatial shader in the project. Both switches are global shader
// parameters (project.godot [shader_globals]) that Ps1Look.cs drives at runtime, so toggling
// them never touches a material.
//
//   Vertex snap: after projection, vertices are rounded to a grid of `ps1_vertex_snap` render
//   pixels. The GTE had no sub-pixel precision, which is where the wobble comes from.
//
//   Affine mapping: the PS1 interpolated texture coordinates linearly in screen space, with no
//   division by depth, so textures swim on anything big or close. Godot only has perspective
//   correct varyings, so the effect is rebuilt: the vertex stage passes `value * w` along with
//   `w`, and the fragment stage divides the two. Both interpolate perspective-correctly, and
//   (sum b_i v_i w_i / w_i) / (sum b_i w_i / w_i) = sum b_i v_i, the screen-space linear value.
//
// Usage, in a shader that wants both:
//
//   varying vec3 a_uv;                       // `uv * ps1_w`, the half of the pair that is not smooth
//   void vertex() {
//       ... compute VERTEX as usual ...
//       vec4 clip = ps1_snap(PROJECTION_MATRIX * (MODELVIEW_MATRIX * vec4(VERTEX, 1.0)),
//                            VIEWPORT_SIZE, PROJECTION_MATRIX);
//       POSITION = clip;
//       ps1_w = clip.w;
//       a_uv = uv * clip.w;
//   }
//   void fragment() { vec3 uv = ps1_resolve(smooth_uv, a_uv, ps1_w); }

global uniform float ps1_vertex_snap;
global uniform bool ps1_affine;
global uniform bool ps1_hard_shadows;

varying float ps1_w;

vec4 ps1_snap(vec4 clip, vec2 viewport_size, mat4 projection) {
	// An orthographic projection is a shadow cascade. Snapping those to the camera's pixel grid
	// would only pull the shadow maps out of register with the geometry they shadow.
	if (ps1_vertex_snap <= 0.0 || projection[3][3] != 0.0 || clip.w <= 0.0) {
		return clip;
	}
	// NDC spans two units across the viewport, so one render pixel is 2 / size of NDC
	vec2 grid = viewport_size * 0.5 / ps1_vertex_snap;
	vec2 ndc = clip.xy / clip.w;
	ndc = floor(ndc * grid + 0.5) / grid;
	return vec4(ndc * clip.w, clip.zw);
}

vec3 ps1_resolve(vec3 smooth_value, vec3 premultiplied, float w) {
	return ps1_affine ? premultiplied / w : smooth_value;
}

// Shadow maps are filtered by the GPU (a bilinear compare over the shadow texel), and even with the
// project's filter set to Hard that leaves the odd half-lit pixel along a shadow edge, which at 240p
// reads as a soft outline. A stencil shadow is lit or it is not, so the sun's shadow is cut at one half.
// Only for directional lights: for the others ATTENUATION is also the distance falloff.
//
// A light() replaces the built-in lighting, so this does the diffuse itself, the same as the built-in
// Lambert. There is no specular to lose: the PS1 look has none.
// Define PS1_DEFAULT_LIGHTING before including this file to retain Godot's built-in lighting.
#ifndef PS1_DEFAULT_LIGHTING
void light() {
	float lit = (ps1_hard_shadows && LIGHT_IS_DIRECTIONAL) ? step(0.5, ATTENUATION) : ATTENUATION;
	DIFFUSE_LIGHT += clamp(dot(NORMAL, LIGHT), 0.0, 1.0) * lit * LIGHT_COLOR / PI;
}
#endif
