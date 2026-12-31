shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled, unshaded;

// 程序化动态烈焰 / 爆炸火球 Shader（零贴图依赖，单次 MultiMesh Draw Call 驱动千簇摇曳烈火）
// INSTANCE_CUSTOM: x=随机相位, y=热度/强度(0..1.6), z=风向摇曳权重(0=爆炸火球, 1=风吹火舌), w=透明度倍率

varying vec4 v_custom;
varying vec3 v_local_pos;
varying vec3 v_world_normal;
varying vec3 v_view_dir;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float noise2d(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

float fbm(vec2 p) {
	float v = 0.0;
	float amp = 0.55;
	for (int i = 0; i < 3; i++) {
		v += amp * noise2d(p);
		p = p * 2.07 + vec2(13.1, 7.7);
		amp *= 0.48;
	}
	return v;
}

void vertex() {
	v_custom = INSTANCE_CUSTOM;
	float seed = INSTANCE_CUSTOM.x;
	float heat = max(0.2, INSTANCE_CUSTOM.y);
	float wind_w = INSTANCE_CUSTOM.z;

	vec3 p = VERTEX;
	// 假定原始网格底部在 y ≈ -0.5..+0.5 或 0..1，统一映射归一化高度 h in [0, 1]
	float h = clamp(p.y + 0.5, 0.0, 1.0);
	float t = TIME * (4.2 + fract(seed) * 2.4) + seed * 17.3;

	if (wind_w > 0.05) {
		// 随风向(向西北 -X,-Z)剧烈甩动与多频扭曲，告别僵硬直立圆锥
		float sway_x = (sin(t + h * 4.5) * 0.24 + cos(t * 1.7 + h * 7.2) * 0.11) * h * h;
		float sway_z = (cos(t * 1.15 + h * 4.0) * 0.22 + sin(t * 1.9 + h * 6.5) * 0.10) * h * h;
		p.x += (sway_x - 0.34 * h * h) * wind_w;
		p.z += (sway_z - 0.18 * h * h) * wind_w;
		// 火焰径向不规则收缩搏动
		float radial_pulse = 1.0 + sin(t * 1.6 + p.y * 5.0) * 0.16 * h;
		p.x *= radial_pulse;
		p.z *= radial_pulse;
		// 顶部火舌动态拉长跳动
		p.y += sin(t * 2.3 + seed) * 0.14 * h * wind_w;
	} else {
		// 爆炸火球：表面剧烈翻滚膨胀凹凸
		float disp = sin(p.x * 5.0 + t) * cos(p.y * 5.0 - t * 1.2) * sin(p.z * 5.0 + t * 0.8);
		p += NORMAL * (disp * 0.18 * clamp(heat, 0.4, 1.4));
	}

	v_local_pos = p;
	VERTEX = p;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_view_dir = normalize(CAMERA_POSITION_WORLD - world_pos);
}

void fragment() {
	float seed = v_custom.x;
	float heat = max(0.15, v_custom.y);
	float wind_w = v_custom.z;
	float alpha_scale = v_custom.w > 0.001 ? v_custom.w : 1.0;

	float h = clamp(v_local_pos.y + 0.5, 0.0, 1.0);
	float angle_u = atan(v_local_pos.z, v_local_pos.x) * 0.6366 + seed * 3.1;
	vec2 flow_uv = vec2(angle_u * 1.8, h * 2.8 - TIME * (2.6 + heat * 1.2));
	float n = fbm(flow_uv);

	float fresnel = abs(dot(normalize(v_world_normal), normalize(v_view_dir)));
	float core_mask;

	if (wind_w > 0.05) {
		// 火焰形态：底部饱满、上部按噪声撕裂成跳跃火舌
		float shape = (1.0 - pow(h, 1.15)) + (n - 0.35) * 0.95;
		core_mask = smoothstep(0.12, 0.58, shape) * smoothstep(0.05, 0.45, fresnel + 0.25);
	} else {
		// 爆炸火球：表面翻涌炽热云团，随时间(alpha_scale)逐步镂空消散为暗红余烬
		float erosion = mix(0.68, 0.12, clamp(alpha_scale, 0.0, 1.0));
		float ball_n = fbm(v_local_pos.xz * 2.2 + vec2(v_local_pos.y * 1.8, -TIME * 2.4 + seed));
		core_mask = smoothstep(erosion, erosion + 0.32, ball_n + fresnel * 0.38);
	}

	// 温度色带：深红边缘 -> 炽烈金橙 -> 耀眼白黄核心
	float temp = clamp((1.0 - h * 0.72) * heat + n * 0.48 + fresnel * 0.28 - 0.25, 0.0, 1.5);
	vec3 col_red    = vec3(0.68, 0.06, 0.01);
	vec3 col_orange = vec3(0.96, 0.34, 0.02);
	vec3 col_yellow = vec3(1.00, 0.78, 0.18);
	vec3 col_white  = vec3(1.00, 0.90, 0.56);

	vec3 fire_col = mix(col_red, col_orange, smoothstep(0.05, 0.45, temp));
	fire_col = mix(fire_col, col_yellow, smoothstep(0.45, 0.88, temp));
	fire_col = mix(fire_col, col_white, smoothstep(0.88, 1.32, temp));

	float final_alpha = clamp(core_mask * alpha_scale, 0.0, 0.92);
	if (final_alpha < 0.04) discard;

	// 克制 HDR 输出（避免叠加 ACES Bloom 把火焰与爆炸球炸成纯白纸片，保留红→橙→金黄层次）
	ALBEDO = fire_col * (0.78 + heat * 0.36);
	ALPHA = final_alpha;
}
