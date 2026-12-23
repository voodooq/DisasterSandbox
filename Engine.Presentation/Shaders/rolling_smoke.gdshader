shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, unshaded;

// 翻滚升腾火灾/爆炸浓烟 Shader：噪声凹凸团块 + 柔和边缘菲涅尔衰减 + 底部烈火暗红映照
// INSTANCE_CUSTOM: x=随机相位, y=底部火光映照强度(0..1), z=深黑程度(0=灰烟, 1=爆炸黑烟), w=透明度(0..1)

varying vec4 v_custom;
varying vec3 v_local_pos;
varying vec3 v_normal_w;
varying vec3 v_view_dir;

float hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 34.5);
	return fract(p.x * p.y);
}

float noise2d(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	return mix(
		mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x),
		mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x),
		u.y
	);
}

void vertex() {
	v_custom = INSTANCE_CUSTOM;
	float seed = INSTANCE_CUSTOM.x;
	float t = TIME * 1.35 + seed * 11.7;

	vec3 p = VERTEX;
	// 令原本光滑的球体变成不断翻滚膨胀的真实烟团
	float billow = sin(p.x * 3.2 + t) * cos(p.y * 3.0 - t * 1.1) * sin(p.z * 3.4 + t * 0.9);
	float billow2 = cos((p.x + p.z) * 5.2 - t * 1.6) * 0.5;
	p += NORMAL * (billow * 0.24 + billow2 * 0.11);

	v_local_pos = p;
	VERTEX = p;
	v_normal_w = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_view_dir = normalize(CAMERA_POSITION_WORLD - world_pos);
}

void fragment() {
	float seed = v_custom.x;
	float fire_bounce = clamp(v_custom.y, 0.0, 1.0);
	float darkness = clamp(v_custom.z, 0.0, 1.0);
	float alpha_mul = clamp(v_custom.w, 0.0, 1.0);

	float n = noise2d(v_local_pos.xz * 2.0 + vec2(v_local_pos.y * 1.5 - TIME * 0.8, seed));
	float ndv = abs(dot(normalize(v_normal_w), normalize(v_view_dir)));

	// 中心厚重、轮廓柔和虚化，消除硬边灰球观感
	float soft_edge = smoothstep(0.18, 0.78, ndv + (n - 0.5) * 0.28);

	vec3 base_gray = mix(vec3(0.24, 0.26, 0.30), vec3(0.07, 0.07, 0.09), darkness);
	// 顶部受日光微微提亮，底部受下方大火反射暗红火光
	float top_lit = smoothstep(-0.3, 0.7, v_normal_w.y);
	vec3 smoke_col = base_gray * (0.68 + top_lit * 0.55 + n * 0.22);

	float bottom_glow = smoothstep(0.35, -0.75, v_normal_w.y) * fire_bounce;
	smoke_col += vec3(0.95, 0.28, 0.04) * bottom_glow * 0.85;

	float final_alpha = clamp(soft_edge * alpha_mul * 0.78, 0.0, 0.82);
	if (final_alpha < 0.03) discard;

	ALBEDO = smoke_col;
	ALPHA = final_alpha;
}
