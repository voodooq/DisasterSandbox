shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, unshaded;

// 真实体积感灾害云雾 Shader（暴风雪白毛风 / 酸雨毒雾 / 火山灰云 / 地震尘霾 / 龙卷风漏斗 / 孢子红潮）
// COLOR.rgb: 灾害雾色（由当前动态灾难或环境驱动）
// INSTANCE_CUSTOM: x=随机相位, y=翻滚速度倍率(0.5..3.0), z=边缘发光/电离强度(0..1), w=不透明度(0..1)

varying vec4 v_color;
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
	v_color = COLOR;
	v_custom = INSTANCE_CUSTOM;
	float seed = INSTANCE_CUSTOM.x;
	float speed = max(0.35, INSTANCE_CUSTOM.y);
	float t = TIME * speed + seed * 9.3;

	vec3 p = VERTEX;
	// 双频有机体积噪声扰动，彻底消除几何球体/圆柱的塑料感
	float billow1 = sin(p.x * 2.8 + t) * cos(p.y * 2.6 - t * 0.85) * sin(p.z * 2.9 + t * 0.75);
	float billow2 = cos((p.x - p.z) * 4.6 + t * 1.45) * sin(p.y * 4.2 + t * 1.1) * 0.45;
	p += NORMAL * (billow1 * 0.26 + billow2 * 0.13);

	v_local_pos = p;
	VERTEX = p;
	v_normal_w = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_view_dir = normalize(CAMERA_POSITION_WORLD - world_pos);
}

void fragment() {
	float seed = v_custom.x;
	float speed = max(0.35, v_custom.y);
	float glow = clamp(v_custom.z, 0.0, 1.0);
	float alpha_mul = clamp(v_custom.w, 0.0, 1.0);

	float n1 = noise2d(v_local_pos.xz * 2.2 + vec2(TIME * 0.35 * speed, seed));
	float n2 = noise2d(v_local_pos.xy * 3.6 - vec2(seed * 0.7, TIME * 0.55 * speed));
	float density_noise = n1 * 0.62 + n2 * 0.38;

	// 菲涅尔柔和羽化：中心略厚、外轮廓彻底柔和透明融合进真实场景
	float ndv = abs(dot(normalize(v_normal_w), normalize(v_view_dir)));
	float soft_edge = smoothstep(0.16, 0.82, ndv + (density_noise - 0.5) * 0.34);

	// 顶部受天空散射提亮，底部贴地略深产生真实立体阴影层次
	float top_shade = smoothstep(-0.55, 0.75, v_normal_w.y);
	vec3 col = v_color.rgb * (0.58 + top_shade * 0.48 + density_noise * 0.24);
	// 电离风暴/孢子/熔岩气团自带微弱内散射辉光
	col += v_color.rgb * (1.0 - ndv) * glow * 0.55;

	float final_alpha = clamp(soft_edge * alpha_mul * (0.45 + density_noise * 0.35), 0.0, 0.72);
	if (final_alpha < 0.025) discard;

	ALBEDO = col;
	ALPHA = final_alpha;
}
