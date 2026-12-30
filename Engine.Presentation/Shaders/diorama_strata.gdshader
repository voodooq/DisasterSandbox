shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// V2 方形微缩沙盘封闭地质剖面裙边 Shader（世界空间三层泥土岩石条纹 + 卵石斑点 + 哑光黏土质感）

uniform vec3 u_layer_top : source_color = vec3(0.76, 0.62, 0.44);    // 浅表沙土层
uniform vec3 u_layer_mid : source_color = vec3(0.49, 0.35, 0.25);    // 暖褐壤土层
uniform vec3 u_layer_deep : source_color = vec3(0.28, 0.20, 0.16);   // 深色基岩层
uniform float u_skirt_bottom_y = -28.0;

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
	// 沿水平切面坐标叠加轻微地质层理波动，告别生硬直线色带
	float horiz = (abs(v_world_normal.x) > 0.5) ? v_world_pos.z : v_world_pos.x;
	float wave = (noise2d(vec2(horiz * 0.025, 3.1)) - 0.5) * 4.2 + sin(horiz * 0.04) * 1.1;
	float y = v_world_pos.y + wave;

	float band1 = smoothstep(-4.8, -2.0, y);
	float band2 = smoothstep(-15.5, -11.5, y);

	vec3 col = mix(u_layer_deep, u_layer_mid, band2);
	col = mix(col, u_layer_top, band1);

	// 细微层间碎纹与嵌在剖面中的浅色小卵石斑点
	float strata = sin(y * 1.45 + noise2d(vec2(horiz * 0.08, y * 0.35)) * 2.5) * 0.045;
	float pebble_n = noise2d(vec2(horiz * 0.16, y * 0.24));
	float pebble = smoothstep(0.83, 0.90, pebble_n) * (1.0 - band1 * 0.65);

	col = col * (0.94 + strata) + vec3(0.16, 0.12, 0.09) * pebble;
	// 底缘轻微环境遮蔽压暗，增强坐落在摄影棚底板上的厚重实体感
	float bottom_ao = smoothstep(u_skirt_bottom_y, u_skirt_bottom_y + 5.5, v_world_pos.y);
	col *= mix(0.76, 1.0, bottom_ao);

	ALBEDO = clamp(col, vec3(0.03), vec3(0.92));
	ROUGHNESS = 0.92;
	METALLIC = 0.0;
	SPECULAR = 0.12;
}
