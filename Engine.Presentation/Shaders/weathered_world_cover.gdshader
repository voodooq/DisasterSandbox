shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back;

// V1 全域建筑/道路/车辆/植被风化与世界空间积雪/积沙覆盖层（以 MaterialOverlay 挂载，不破坏原始 GLB 贴图与 UV）：
// - 通过朝上法线 v_world_normal.y 在屋顶、路缘、车顶与树冠自然叠加积雪/积沙/灰烬；
// - 叠加低饱和度气候薄雾层，彻底消除“鲜艳塑料玩具放在写实泥雪地”的割裂感。

uniform vec3 u_cover_color : source_color = vec3(0.90, 0.93, 0.97);
uniform float u_cover_amount : hint_range(0.0, 1.0) = 0.10;
uniform vec3 u_weather_tint : source_color = vec3(0.86, 0.84, 0.78);
uniform float u_wash_alpha : hint_range(0.0, 0.45) = 0.12;
uniform float u_noise_scale = 0.08;

varying vec3 v_world_pos;
varying vec3 v_world_normal;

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
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}

void fragment() {
	float n = noise2d(v_world_pos.xz * u_noise_scale);
	float n_fine = noise2d(v_world_pos.xz * (u_noise_scale * 3.1) + vec2(4.7, -9.2));

	// 朝上的屋顶、路面边缘、引擎盖获得世界空间积雪/积沙覆盖；立面仅保留柔和灰尘风化洗色
	float up_factor = smoothstep(0.56, 0.90, v_world_normal.y);
	float patch_mask = smoothstep(0.24, 0.78, n * 0.65 + n_fine * 0.35);
	float cover_alpha = up_factor * u_cover_amount * (0.45 + patch_mask * 0.62);

	// 低频风化色罩（将高饱和玩具色彩压低并拉向灾种色温）
	float base_wash = u_wash_alpha * (0.78 + n * 0.35);
	float out_alpha = clamp(max(base_wash, cover_alpha), 0.0, 0.86);

	vec3 col = mix(u_weather_tint, u_cover_color, clamp(cover_alpha / max(out_alpha, 0.001), 0.0, 1.0));
	// 随高度微弱做底部尘垢/顶部提亮层次感
	col *= mix(0.88, 1.04, smoothstep(0.0, 14.0, v_world_pos.y));

	ALBEDO = col;
	ALPHA = out_alpha;
	// V2 哑光黏土微缩风
	ROUGHNESS = mix(0.90, 0.84, cover_alpha);
	METALLIC = 0.0;
}
