// 16-rook stratification, one sample in every row and column of a 16x16 pixel subdivision.
const int rows[16] = int[16](8, 0, 12, 6, 2, 10, 14, 5, 1, 9, 13, 3, 7, 11, 15, 4);

int signs(vec4 value) {
	ivec4 bits = ivec4(step(vec4(0.0), value));
	return bits.x | (bits.y << 1) | (bits.z << 2) | (bits.w << 3);
}

int lookup_mask(int row, int index) {
	ivec4 pairs = ivec4(texelFetch(programs, ivec2(6 + (index >> 3), row), 0));
	return (pairs[(index >> 1) & 3] >> (8 * (index & 1))) & 255;
}

vec2 sample_offset(int i) {
	return (vec2(float(i), float(rows[i])) + 0.5) / 16.0 - 0.5;
}

void read_program(int row, vec2 offset, mat2 j, out vec4 h, out vec4 hx, out vec4 hy,
		out vec4 u_dx, out vec4 u_dy) {
	vec4 vx = texelFetch(programs, ivec2(0, row), 0);
	vec4 vy = texelFetch(programs, ivec2(1, row), 0);
	vec4 v = texelFetch(programs, ivec2(2, row), 0) + offset.x * vx + offset.y * vy;
	vec4 ux = texelFetch(programs, ivec2(3, row), 0);
	vec4 uy = texelFetch(programs, ivec2(4, row), 0);
	vec4 u = texelFetch(programs, ivec2(5, row), 0) + offset.x * ux + offset.y * uy;
	u_dx = ux * j[0].x + uy * j[0].y; u_dy = ux * j[1].x + uy * j[1].y;
	vec4 v_dx = vx * j[0].x + vy * j[0].y, v_dy = vx * j[1].x + vy * j[1].y;
	h = v - u*u;
	hx = v_dx - 2.0*u*u_dx;
	hy = v_dy - 2.0*u*u_dy;
}

void fragment() {
	vec2 uv = clamp(ps1_resolve(vec3(UV, 0.0), affine_uv, ps1_w).xy, 0.0, 1.0);
	vec2 g = uv * domain;
	mat2 j = mat2(dFdx(g), dFdy(g));
	vec2 extent = 0.5 * (abs(j[0]) + abs(j[1]));
	ivec2 grid = textureSize(cells, 0);
	ivec2 tile = min(ivec2(uv * vec2(grid)), grid - 1);
	vec2 size = domain / vec2(grid);
	vec2 offset = g - (vec2(tile) + 0.5) * size;
	int level = 0;
	bool outside = false;
	if (any(greaterThan(abs(offset) + extent, 0.5 * size + halo))) {
		// The smallest power-of-two margin encompassing the half-footprint is
		// sufficient at any position inside the selected cell.
		int needed = int(ceil(log2(max(extent.x, extent.y) / halo)));
		level = clamp(needed, 0, textureQueryLevels(cells) - 1);
		float scale = exp2(float(level));
		tile >>= level;
		size *= scale;
		offset = g - (vec2(tile) + 0.5) * size;
		outside = needed > level && any(greaterThan(abs(offset) + extent, 0.5 * size + halo*scale));
	}
	vec4 cell = texelFetch(cells, tile, level);
	int descriptor = int(cell.w);
	int a = descriptor & 255;
	int b = (descriptor >> 8) & 255;
	int program = -1 - descriptor;
	vec4 h = vec4(0.0), hx = vec4(0.0), hy = vec4(0.0);
	vec4 ux = vec4(0.0), uy = vec4(0.0);
	float side = 0.0, dx = 0.0, dy = 0.0;
	bool sample_geometry = descriptor >= 65536;
	if (outside) {
		// A sample can leave the certified rectangle. Test the complete drawing.
		program = -1;
		sample_geometry = true;
		a = 0;
		b = 255;
	} else if (program >= 0) {
		read_program(program, offset + cell.xy, j, h, hx, hy, ux, uy);
		vec4 du = 0.5 * (abs(ux) + abs(uy));
		vec4 curvature = du * du;
		vec4 bound = 0.5 * (abs(hx) + abs(hy)) + curvature;
		int index = signs(h);
		int changing = signs(bound - abs(h)) & signs(bound - vec4(1e-15));
		if (changing == 0) {
			a = lookup_mask(program, index);
			b = a;
		} else if ((changing & (changing - 1)) == 0) {
			int k = changing == 1 ? 0 : (changing == 2 ? 1 : (changing == 4 ? 2 : 3));
			a = lookup_mask(program, index & ~changing);
			b = lookup_mask(program, index | changing);
			side = h[k]; dx = hx[k]; dy = hy[k];
			sample_geometry = a != b && curvature[k] > 0.005 * (abs(dx) + abs(dy));
		} else {
			sample_geometry = true;
		}
	} else if (!sample_geometry && a != b) {
		side = dot(cell.xy, g) + cell.z;
		dx = dot(cell.xy, j[0]);
		dy = dot(cell.xy, j[1]);
		if (abs(side) >= 0.5 * (abs(dx) + abs(dy))) {
			a = side >= 0.0 ? b : a;
			b = a;
		}
	}

	vec4 total = vec4(0.0);
	bool multisample = sample_geometry || filter_paint(g, j, a | b);
	if (!multisample) {
		total = paint(g, a);
		if (a != b) total = mix(total, paint(g, b), box_coverage(side, dx, dy));
#ifdef HAS_REPEAT_INTEGRAL
	} else if (!sample_geometry && a == b) {
		multisample = !integrated_repeat(g, j, a, total);
#endif
	}
	if (multisample) {
		for (int i = 0; i < 16; i++) {
			vec2 t = sample_offset(i);
			vec2 p = g + j * t;
			int mask = a;
			if (sample_geometry && program < 0) {
				mask = resolve_mask(p, a, b);
			} else if (program >= 0 && (sample_geometry || a != b)) {
				vec4 du = t.x * ux + t.y * uy;
				mask = lookup_mask(program, signs(h + t.x * hx + t.y * hy - du * du));
			} else if (a != b) {
				mask = side + t.x * dx + t.y * dy >= 0.0 ? b : a;
			}
			total += paint(p, mask);
		}
		total /= 16.0;
	}
	ALBEDO = total.rgb * tint.rgb * tint.a * opacity;
	ALPHA = total.a * tint.a * opacity;
}
