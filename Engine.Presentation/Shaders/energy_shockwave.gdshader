shader_type spatial;
render_mode blend_add, depth_draw_never, cull_disabled, unshaded;

// 爆炸冲击波光环 & 外星高能轨道光束专用加法发光 Shader
// INSTANCE_CUSTOM: x=类型(0=爆炸冲击波橙金, 1=外星轨道青紫光束), y=脉冲速度, z=HDR亮度倍率, w=透明度(0..1)

varying vec4 v_custom;
varying vec3 v_local_pos;

void vertex() {
	v_custom = INSTANCE_CUSTOM;
	v_local_pos = VERTEX;
}

void fragment() {
	float mode = v_custom.x;
	float pulse_speed = max(1.0, v_custom.y);
	float boost = max(0.5, v_custom.z);
	float alpha = clamp(v_custom.w, 0.0, 1.0);

	float wave = 0.72 + 0.28 * sin(v_local_pos.y * 8.0 - TIME * pulse_speed * 6.0);
	vec3 col;
	if (mode < 0.5) {
		// 爆炸冲击波 / 炙热闪光：橙黄白高能冲击波
		col = mix(vec3(1.0, 0.42, 0.08), vec3(1.0, 0.92, 0.65), wave * 0.7);
	} else {
		// 外星人轨道光束：高能青白内芯 + 霓虹洋红脉冲
		col = mix(vec3(0.18, 0.88, 1.0), vec3(1.0, 0.22, 0.68), 0.35 + 0.35 * sin(TIME * 12.0 + v_local_pos.y * 4.0));
	}

	float final_a = clamp(alpha * wave, 0.0, 1.0);
	if (final_a < 0.02) discard;

	ALBEDO = col * boost;
	ALPHA = final_a;
}
