shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

// =========================================================================
// 千人拟人化 4 通道顶点色换肤/换装 Shader (Godot 4.3+ MultiMeshInstance3D)
// -------------------------------------------------------------------------
// 重要配置：MultiMesh.UseColors = false, MultiMesh.UseCustomData = true
// 这样 VERTEX COLOR (COLOR) 保持 100% 纯净的 4 通道部位遮罩：
//   COLOR.r = 皮肤区域 (头部、颈部、裸露手部)
//   COLOR.g = 上衣/职业制服区域
//   COLOR.b = 裤装/裙装区域
//   COLOR.a = 头发/鞋帽细节区域
//
// INSTANCE_CUSTOM (vec4) 解包协议：
//   .x = floor(x): 肤色索引 [0..7] | fract(x): 僵尸化灰绿肤色偏移 [0..0.99]
//   .y = 上衣/职业色索引 [0..15] (12=医生白大褂, 13=警服蓝, 14=工程橙, 15=领袖风衣)
//   .z = floor(z / 16.0): 发色索引 [0..5] | mod(z, 16.0): 裤装色索引 [0..7]
//   .w = 行走/奔跑动画相位 (弧度) + 恐慌摆动幅度
// =========================================================================

uniform float roughness_val : hint_range(0.2, 1.0) = 0.72;
uniform float rim_strength : hint_range(0.0, 1.0) = 0.25;
uniform float sway_amplitude : hint_range(0.0, 0.2) = 0.065;

varying vec4 v_mask;
varying vec4 v_custom;

// 8 档自然真实肤色色板
vec3 get_skin_color(int idx) {
    if (idx == 0) return vec3(0.96, 0.84, 0.75); // 浅白
    if (idx == 1) return vec3(0.93, 0.78, 0.65); // 暖白
    if (idx == 2) return vec3(0.89, 0.73, 0.56); // 东亚暖黄
    if (idx == 3) return vec3(0.82, 0.65, 0.48); // 小麦色
    if (idx == 4) return vec3(0.74, 0.56, 0.40); // 橄榄棕
    if (idx == 5) return vec3(0.62, 0.44, 0.30); // 浅棕
    if (idx == 6) return vec3(0.46, 0.31, 0.21); // 深棕
    return vec3(0.32, 0.21, 0.15);               // 深褐肤色
}

// 16 档上衣/职业制服色板
vec3 get_top_color(int idx) {
    if (idx == 0)  return vec3(0.22, 0.46, 0.72); // 牛仔蓝
    if (idx == 1)  return vec3(0.76, 0.28, 0.28); // 砖红
    if (idx == 2)  return vec3(0.24, 0.56, 0.42); // 森林绿
    if (idx == 3)  return vec3(0.84, 0.66, 0.26); // 姜黄
    if (idx == 4)  return vec3(0.54, 0.38, 0.66); // 丁香紫
    if (idx == 5)  return vec3(0.82, 0.84, 0.86); // 浅灰白
    if (idx == 6)  return vec3(0.26, 0.30, 0.36); // 炭灰
    if (idx == 7)  return vec3(0.86, 0.48, 0.32); // 珊瑚橙
    if (idx == 8)  return vec3(0.20, 0.62, 0.66); // 湖蓝
    if (idx == 9)  return vec3(0.68, 0.54, 0.42); // 卡其驼色
    if (idx == 10) return vec3(0.74, 0.40, 0.56); // 烟粉
    if (idx == 11) return vec3(0.36, 0.48, 0.30); // 橄榄绿
    if (idx == 12) return vec3(0.95, 0.97, 0.99); // [医生] 白大褂
    if (idx == 13) return vec3(0.11, 0.20, 0.42); // [警员] 深蓝制服
    if (idx == 14) return vec3(0.95, 0.48, 0.08); // [工程师] 反光橙马甲
    return vec3(0.18, 0.22, 0.28);                // [社区领袖] 深色风衣
}

// 8 档裤装/裙装色板
vec3 get_bottom_color(int idx) {
    if (idx == 0) return vec3(0.16, 0.22, 0.32); // 深蓝牛仔
    if (idx == 1) return vec3(0.14, 0.15, 0.18); // 黑色西裤
    if (idx == 2) return vec3(0.42, 0.38, 0.32); // 卡其工装
    if (idx == 3) return vec3(0.28, 0.30, 0.34); // 深灰运动裤
    if (idx == 4) return vec3(0.32, 0.24, 0.20); // 咖啡棕
    if (idx == 5) return vec3(0.24, 0.34, 0.48); // 浅丹宁蓝
    if (idx == 6) return vec3(0.22, 0.28, 0.24); // 军绿
    return vec3(0.38, 0.36, 0.40);               // 中灰
}

// 6 档自然发色色板
vec3 get_hair_color(int idx) {
    if (idx == 0) return vec3(0.10, 0.09, 0.09); // 纯黑
    if (idx == 1) return vec3(0.24, 0.16, 0.11); // 深棕
    if (idx == 2) return vec3(0.45, 0.26, 0.15); // 栗色
    if (idx == 3) return vec3(0.76, 0.62, 0.36); // 金发
    if (idx == 4) return vec3(0.82, 0.84, 0.86); // 老人银白
    return vec3(0.48, 0.50, 0.52);               // 花白灰
}

void vertex() {
    v_mask = COLOR;
    v_custom = INSTANCE_CUSTOM;

    // 零 Skeleton3D 开销的 GPU 程序化步态摆动（上身轻微左右摇摆 + 腿部前后交错）
    float phase = INSTANCE_CUSTOM.w;
    if (abs(phase) > 0.001) {
        float stride = sin(phase);
        // 腿部区域 (COLOR.b > 0.5) 前后跨步摆动
        if (COLOR.b > 0.5 && VERTEX.y < 0.75) {
            float leg_sign = VERTEX.x >= 0.0 ? 1.0 : -1.0;
            VERTEX.z += stride * leg_sign * sway_amplitude * (0.8 - VERTEX.y);
        }
        // 上身与头部轻微起伏与摆动
        VERTEX.y += abs(stride) * 0.055;
        VERTEX.x += stride * 0.02 * clamp(VERTEX.y, 0.0, 1.6);
    }
}

void fragment() {
    int skin_idx   = int(clamp(floor(v_custom.x), 0.0, 7.0));
    float zombie_t = clamp(fract(v_custom.x), 0.0, 0.99);
    int top_idx    = int(clamp(round(v_custom.y), 0.0, 15.0));
    int hair_idx   = int(clamp(floor(v_custom.z / 16.0), 0.0, 5.0));
    int bot_idx    = int(clamp(mod(v_custom.z, 16.0), 0.0, 7.0));

    vec3 skin_col = get_skin_color(skin_idx);
    // 僵尸转化平滑偏移至灰绿色肤色
    skin_col = mix(skin_col, vec3(0.40, 0.52, 0.35), zombie_t);

    vec3 top_col  = get_top_color(top_idx);
    vec3 bot_col  = get_bottom_color(bot_idx);
    vec3 hair_col = get_hair_color(hair_idx);

    // 按 4 通道顶点色遮罩混合最终像素颜色
    float w_sum = max(0.001, v_mask.r + v_mask.g + v_mask.b + v_mask.a);
    vec3 final_albedo = (
        skin_col * v_mask.r +
        top_col  * v_mask.g +
        bot_col  * v_mask.b +
        hair_col * v_mask.a
    ) / w_sum;

    ALBEDO = final_albedo;
    ROUGHNESS = roughness_val;
    METALLIC = 0.04;
    RIM = rim_strength;
    RIM_TINT = 0.35;
}
