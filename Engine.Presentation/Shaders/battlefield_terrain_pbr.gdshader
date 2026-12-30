shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// V1 微缩战场动态地貌 PBR Shader（兼容 Forward+ 与 gl_compatibility）：
// 通过程序化多频噪声叠加雪原风纹/戈壁沙浪/焦土龟裂/陡坡岩石，并支持全域色系动态切换。

uniform vec3 u_ground_a : source_color = vec3(0.31, 0.38, 0.27);
uniform vec3 u_ground_b : source_color = vec3(0.24, 0.29, 0.22);
uniform vec3 u_cover_color : source_color = vec3(0.46, 0.45, 0.40);
uniform float u_cover_amount : hint_range(0.0, 1.0) = 0.12;
uniform float u_rock_tint : hint_range(0.0, 1.0) = 0.55;
uniform float u_desat : hint_range(0.0, 0.6) = 0.30;
uniform vec3 u_weather_tint : source_color = vec3(0.86, 0.84, 0.78);
uniform float u_tint_strength : hint_range(0.0, 0.6) = 0.14;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_vert_color;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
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

float fbm(vec2 p) {
	float v = 0.0;
	float a = 0.5;
	for (int i = 0; i < 3; i++) {
		v += a * noise2d(p);
		p = p * 2.07 + vec2(13.1, 7.7);
		a *= 0.5;
	}
	return v;
}

void vertex() {
	v_vert_color = COLOR;
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}

void fragment() {
	vec2 wp = v_world_pos.xz;
	float macro = fbm(wp * 0.018);
	float mid = fbm(wp * 0.075 + vec2(19.3, -11.4));
	float micro = noise2d(wp * 0.38);

	// 1. V2 基础地貌配色：充分保留顶点语义分区色（西北岩山/中部绿草/东北岩石岬角/东南金黄沙滩/海床卵石）
	vec3 theme_ground = mix(u_ground_b, u_ground_a, smoothstep(0.22, 0.78, macro));
	vec3 albedo = mix(v_vert_color.rgb, theme_ground, 0.28);

	// 2. 细腻风蚀条纹 / 车辙沙纹 / 雪地起伏微起伏
	float wind_streak = sin(wp.x * 0.14 + wp.y * 0.09 + mid * 2.6) * 0.5 + 0.5;
	albedo *= mix(0.86, 1.12, mid * 0.65 + wind_streak * 0.35);

	// 3. 陡坡岩石混合
	float slope_up = clamp(v_world_normal.y, 0.0, 1.0);
	float rock_mask = 1.0 - smoothstep(0.68, 0.90, slope_up);
	vec3 rock_col = mix(vec3(0.28, 0.27, 0.26), u_ground_b * 0.78, 0.35) * (0.85 + micro * 0.30);
	albedo = mix(albedo, rock_col, rock_mask * u_rock_tint);

	// 4. 缓坡与顶面自然积雪/积沙/火山灰覆盖层
	float cover_noise = smoothstep(0.28, 0.76, macro * 0.55 + mid * 0.45);
	float cover_mask = smoothstep(0.58, 0.88, slope_up) * u_cover_amount * (0.65 + cover_noise * 0.55);
	albedo = mix(albedo, u_cover_color * (0.90 + micro * 0.16), clamp(cover_mask, 0.0, 0.92));

	// 5. 全域低饱和度与统一气候色偏（消除塑料高饱和感）
	float lum = dot(albedo, vec3(0.299, 0.587, 0.114));
	albedo = mix(albedo, vec3(lum), u_desat);
	albedo = mix(albedo, albedo * u_weather_tint, u_tint_strength);

	ALBEDO = clamp(albedo, vec3(0.02), vec3(0.95));
	// V2 哑光黏土微缩质感：抑制油腻塑料高光
	ROUGHNESS = clamp(0.84 + (1.0 - cover_mask) * 0.10 + (micro - 0.5) * 0.06, 0.80, 0.96);
	METALLIC = 0.0;
	SPECULAR = mix(0.14, 0.24, cover_mask);
}
