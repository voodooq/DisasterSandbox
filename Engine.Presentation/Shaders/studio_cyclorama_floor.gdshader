shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// V2-A 无缝摄影棚接影底板 Shader：
// 核心区（r < u_fade_inner）完整接住整块方形微缩沙盘投射的修长斜影；
// 外圈（u_fade_inner -> u_fade_outer）按径向距离平滑渐隐融入 WorldEnvironment 背景色，杜绝低仰角露出地平线接缝。

uniform vec3 u_studio_color : source_color = vec3(0.78, 0.57, 0.46);
uniform float u_fade_inner = 560.0;
uniform float u_fade_outer = 1650.0;

varying vec3 v_world_pos;

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	float r = length(v_world_pos.xz);
	float fade = 1.0 - smoothstep(u_fade_inner, u_fade_outer, r);
	if (fade < 0.004) discard;

	// 中心微微聚光暖亮，向外柔和沉入纯色背景，呈现棚拍无影墙质感
	float soft_spot = 1.0 + (1.0 - smoothstep(0.0, u_fade_inner * 1.15, r)) * 0.045;
	ALBEDO = clamp(u_studio_color * soft_spot, vec3(0.02), vec3(0.98));
	ROUGHNESS = 0.98;
	METALLIC = 0.0;
	SPECULAR = 0.0;
	ALPHA = fade;
}
