shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx;

// V2 东南半透明树脂切面海湾 Shader（含海啸水位联动）：
// - 基于 DEPTH_TEXTURE 呈现浅水透明青绿 -> 深水墨绿渐变，清晰透出海底礁石与水草；
// - 在水深 < 0.85m 的岸线与礁石周边生成柔和动态白沫浪花；
// - u_water_level 可由海啸/倒灌灾害实时抬升漫过沙滩。

uniform sampler2D depth_tex : hint_depth_texture, repeat_disable, filter_nearest;
uniform vec3 u_shallow_color : source_color = vec3(0.28, 0.72, 0.68);
uniform vec3 u_deep_color : source_color = vec3(0.09, 0.28, 0.30);
uniform vec3 u_foam_color : source_color = vec3(0.94, 0.96, 0.95);
uniform vec3 u_ice_shallow_color : source_color = vec3(0.76, 0.90, 0.96);
uniform vec3 u_ice_deep_color : source_color = vec3(0.42, 0.66, 0.80);
uniform float u_water_level = 0.0;
uniform float u_ice_amount = 0.0;    // 极寒暴雪局平滑切换为冻冰/冷青霜白质感 (0=液态玻璃水, 1=冻冰)
uniform float u_is_side_slice = 0.0; // 1.0 表示外缘垂直透明树脂水体切面
uniform float u_lite_opaque = 0.0;   // --cloud-cpu-lite 下回落轻量不透明渐变

varying vec3 v_world_pos;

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
	vec3 p = VERTEX;
	if (u_is_side_slice < 0.5) {
		float ripple_amp = mix(0.18, 0.02, clamp(u_ice_amount, 0.0, 1.0));
		float ripple = sin(p.x * 0.09 + TIME * 1.45) * cos(p.z * 0.11 - TIME * 1.15) * ripple_amp;
		p.y += u_water_level + ripple;
	}
	VERTEX = p;
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	float ice = clamp(u_ice_amount, 0.0, 1.0);
	vec3 shallow_c = mix(u_shallow_color, u_ice_shallow_color, ice);
	vec3 deep_c = mix(u_deep_color, u_ice_deep_color, ice);

	if (u_is_side_slice > 0.5) {
		// 垂直透明树脂水体切面：从表层青绿（极寒时冷青冰层）渐变至海床深色
		float depth_t = clamp((u_water_level - v_world_pos.y) / 12.0, 0.0, 1.0);
		vec3 side_col = mix(shallow_c * 1.05, deep_c * 0.78, smoothstep(0.0, 1.0, depth_t));
		float rim = smoothstep(0.45, 0.0, abs(v_world_pos.y - u_water_level));
		side_col = mix(side_col, u_foam_color, rim * mix(0.55, 0.85, ice));
		ALBEDO = side_col;
		ALPHA = mix(mix(0.48, 0.80, depth_t), 0.94, max(u_lite_opaque, ice * 0.75));
		ROUGHNESS = mix(0.22, 0.52, ice);
		SPECULAR = mix(0.55, 0.35, ice);
	} else {
		float water_depth = 3.5;
		if (u_lite_opaque < 0.5) {
			float raw_depth = texture(depth_tex, SCREEN_UV).r;
			vec3 ndc = vec3(SCREEN_UV * 2.0 - 1.0, raw_depth);
			vec4 view_pos = INV_PROJECTION_MATRIX * vec4(ndc, 1.0);
			view_pos.xyz /= view_pos.w;
			float scene_dist = -view_pos.z;
			float surf_dist = -VERTEX.z;
			water_depth = max(0.0, scene_dist - surf_dist);
		} else {
			water_depth = clamp((v_world_pos.x + v_world_pos.z - 330.0) * 0.06, 0.4, 10.0);
		}

		float shallow_t = clamp(water_depth / 7.5, 0.0, 1.0);
		vec3 col = mix(shallow_c, deep_c, smoothstep(0.0, 1.0, shallow_t));

		// 液态动态波纹光泽 / 冻冰霜白裂纹
		float wave_speed = mix(1.0, 0.0, ice);
		float n = noise2d(v_world_pos.xz * 0.09 + vec2(TIME * 0.28 * wave_speed, -TIME * 0.22 * wave_speed));
		float n2 = noise2d(v_world_pos.xz * 0.19 - vec2(TIME * 0.18 * wave_speed, TIME * 0.26 * wave_speed));
		float crack = smoothstep(0.48, 0.52, abs(noise2d(v_world_pos.xz * 0.075) - 0.5) * 2.0) * 0.55;
		col *= (0.93 + n * 0.14);
		col = mix(col, u_foam_color, ice * (0.28 * n + crack * 0.32));

		// 水深 < 0.85m 岸线与礁石周围生成动态白沫浪花（极寒时转为固定冰沿霜带）
		float foam_band = 1.0 - smoothstep(0.10, 0.88, water_depth);
		float wave_line = mix(
			smoothstep(0.45, 0.85, sin(water_depth * 6.5 - TIME * 2.8 + n2 * 3.0) * 0.5 + 0.5),
			0.92,
			ice
		);
		float foam = clamp(foam_band * (0.42 + wave_line * 0.65) + smoothstep(0.76, 0.94, n * n2 * 1.45) * 0.22, 0.0, 0.94);

		ALBEDO = mix(col, u_foam_color, foam);
		float base_alpha = mix(mix(0.46, 0.84, shallow_t), 0.94, max(u_lite_opaque, ice * 0.68));
		ALPHA = clamp(base_alpha + foam * 0.35, 0.0, 0.96);
		ROUGHNESS = mix(mix(0.18, 0.55, foam), mix(0.44, 0.72, foam), ice);
		METALLIC = mix(0.02, 0.0, ice);
		SPECULAR = mix(0.58, 0.38, ice);
	}
}
