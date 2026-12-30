shader_type spatial;
render_mode unshaded, fog_disabled, cull_disabled, blend_mix, depth_draw_never;

// 长焦距 3D Diegetic 浮牌专用着色器：强制 fog_disabled + unshaded，
// 保证 100m~338m 26° 长焦与暴风雪/毒雾灾难下文字与边框依然锐利高对比不洗白。

uniform sampler2D u_badge_tex : source_color, filter_linear, repeat_disable;
uniform vec4 u_tint : source_color = vec4(1.0, 1.0, 1.0, 1.0);

void vertex() {
	// 始终面向相机的水平/全景 Billboard 矩阵（保持缩放大小不受旋转影响）
	float sx = length(MODEL_MATRIX[0].xyz);
	float sy = length(MODEL_MATRIX[1].xyz);
	float sz = length(MODEL_MATRIX[2].xyz);
	vec3 cam_right = normalize(INV_VIEW_MATRIX[0].xyz);
	vec3 cam_up = normalize(INV_VIEW_MATRIX[1].xyz);
	vec3 cam_fwd = normalize(INV_VIEW_MATRIX[2].xyz);
	MODELVIEW_MATRIX = VIEW_MATRIX * mat4(
		vec4(cam_right * sx, 0.0),
		vec4(cam_up * sy, 0.0),
		vec4(cam_fwd * sz, 0.0),
		MODEL_MATRIX[3]
	);
}

void fragment() {
	vec4 tex = texture(u_badge_tex, UV) * u_tint;
	if (tex.a < 0.04) discard;
	ALBEDO = tex.rgb;
	ALPHA = tex.a;
}
