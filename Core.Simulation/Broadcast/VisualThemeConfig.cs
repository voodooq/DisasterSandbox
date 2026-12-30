using Core.Simulation.Disasters;

namespace Core.Simulation.Broadcast;

/// <summary>
/// V1 微缩战场电影级地貌气候主题
/// </summary>
public enum BiomeThemeKind : byte
{
    Temperate = 0,     // 晴朗低饱和现代城镇
    BlizzardSnow = 1,  // 极寒暴雪白原（对应冷雪覆顶 + 冰蓝斜影）
    DesertArid = 2,    // 干旱热浪/战争黄沙戈壁（对应暖沙覆盖 + 干燥尘雾）
    ScorchedAsh = 3,   // 火山/核爆/特大火灾灰黑焦土
    ToxicBlight = 4,   // 酸雨/毒雾/瘟疫/孢子/丧尸枯黄暗绿疫区
    IonStorm = 5       // EMP/磁暴/外星入侵冷紫电离苍穹
}

/// <summary>
/// 轻量 RGB 浮点颜色值（Core.Simulation 零 Godot 依赖，便于单元测试与跨层复用）
/// </summary>
public readonly record struct RgbColor(float R, float G, float B);

/// <summary>
/// 单个灾种对应的全域色系与积雪/积沙覆盖参数
/// </summary>
public sealed record BiomeThemeProfile(
    BiomeThemeKind Kind,
    string DisplayLabel,
    float DesaturationAmount,
    RgbColor WeatherTint,
    float WeatherTintStrength,
    RgbColor GroundBaseA,
    RgbColor GroundBaseB,
    RgbColor CoverColor,
    float WorldCoverAmount,
    RgbColor SkyTop,
    RgbColor SkyHorizon,
    RgbColor FogColor,
    float FogDensity,
    RgbColor SunColor,
    float SunEnergy,
    float AmbientEnergy);

/// <summary>
/// V1 微缩战场 26° 长焦距与性能预算统一单一数据源（所有镜头、阴影、雾效、SSAO 与 AutoDirector 严格引用本常量）
/// </summary>
public static class MiniatureBattlefieldConfig
{
    public const float TelephotoFovDeg = 26.0f;
    public const float DistanceScaleFactor = 2.35f;      // 相对旧广角（~55°）的等效焦距放大倍率（2.25×~2.50×）
    public const float CloseupZoomMeters = 100.0f;       // 特写标尺基准：95m~105m（街区级特写）
    public const float SoloPortraitStartZoomMeters = 78.0f; // 单人特写电影推轨入镜距（平滑推进至单人近景）
    public const float SoloPortraitZoomMeters = 52.0f;      // 黄金单人特写焦距（26° FOV 下清晰看清人物姿态与服装）
    public const float SoloPortraitPitchStart = 0.78f;      // 入镜稍高俯角（优雅摇臂压低落位）
    public const float SoloPortraitPitchEnd = 0.62f;        // 单人特写黄金低斜角
    public const float SoloPortraitLeadRoomMaxMeters = 3.2f; // 移动跟拍前导视线留白上限
    public const float MidZoomMeters = 130.0f;           // 中景标尺：115m~145m
    public const float KaijuZoomMinMeters = 165.0f;      // 怪兽专属镜头下限（26° FOV 下 50m 巨兽占屏 ~66%，不切头脚）
    public const float KaijuZoomDefaultMeters = 178.0f;  // 怪兽专属镜头默认距
    public const float KaijuZoomMaxMeters = 190.0f;      // 怪兽专属镜头上限（50m 巨兽占屏 ~57%）
    public const float OverviewZoomMeters = 322.0f;      // 全景标尺：305m~338m
    public const float MinManualZoomMeters = 28.0f;      // 手动最近拉距（旧 12m × 2.33）
    public const float MaxManualZoomMeters = 1550.0f;    // 手动最远拉距
    public const float CameraFarMeters = 4500.0f;        // 长焦远裁切面
    public const float CameraPitchCloseup = 0.72f;       // ~41° 黄金斜俯角（手机竖握小窗最清晰）
    public const float CameraPitchOverview = 0.84f;      // ~48° 宏大沙盘俯角

    public const float ShadowMaxDistanceMeters = 580.0f; // 覆盖 322m 长焦全景下整块沙盘投向影棚底板的完整斜影
    public const int ShadowCascadeCount = 4;             // 4 级阴影级联
    public const float SunPitchDeg = 30.0f;              // 低角度斜阳（28°~35°），拉出硬朗修长斜影
    public const float SsaoRadius = 2.6f;                // 长焦深度精调 SSAO 半径，防止建筑接缝断层或黑边
    public const float SsaoIntensity = 1.65f;
    public const float BloomHdrThreshold = 1.02f;

    // V2-A 默认温暖日落桃金/沙褐摄影棚 + 暖琥珀斜阳 + 暖紫灰柔和阴影
    public static readonly RgbColor DefaultStudioBg = new(0.78f, 0.57f, 0.46f);
    public static readonly RgbColor DefaultStudioSunColor = new(1.00f, 0.80f, 0.58f);
    public static readonly RgbColor DefaultStudioAmbientColor = new(0.66f, 0.58f, 0.68f);
    public const float DefaultStudioSunEnergy = 1.38f;
    public const float DefaultStudioAmbientEnergy = 0.66f;
    public const float DefaultStudioFogDensity = 0.00032f;

    public const float GlobalDesaturationMin = 0.25f;
    public const float GlobalDesaturationMax = 0.35f;
    public const float GlobalDesaturationDefault = 0.30f;

    public const int MaxPermanentScorchCraters = 100;    // 永久弹坑环形复用池硬上限
    public const int MaxPermanentRubblePieces = 400;     // 永久碎瓦砾 MultiMesh 环形复用池硬上限
    public const int MaxSkySmokeArcTrails = 24;          // 高空划过天际的白烟弧线弹道上限

    /// <summary>
    /// 依据本局真实灾难模块组合解析微缩战场全域地貌色系（确保地形、路缘、屋顶、建筑、车辆同色系统一）
    /// </summary>
    public static BiomeThemeProfile ResolveBiomeTheme(IReadOnlyList<IDisasterModule>? disasters)
    {
        if (disasters == null || disasters.Count == 0)
            return GetPreset(BiomeThemeKind.Temperate);

        for (int i = 0; i < disasters.Count; i++)
        {
            if (disasters[i] is not ProceduralDisasterModule pm) continue;
            var pr = pm.Profile;

            if ((pr.ThermalExtreme >= 0.55f && pr.FireHeat < 0.35f)
                || pr.Name.Contains("雪", StringComparison.Ordinal)
                || pr.Name.Contains("冰", StringComparison.Ordinal)
                || pr.Name.Contains("寒", StringComparison.Ordinal))
            {
                return GetPreset(BiomeThemeKind.BlizzardSnow);
            }

            if (pr.EmpDisrupt >= 0.65f
                || pr.Name.Contains("磁暴", StringComparison.Ordinal)
                || pr.Name.Contains("太阳风暴", StringComparison.Ordinal))
            {
                return GetPreset(BiomeThemeKind.IonStorm);
            }

            if (pr.Name.Contains("旱", StringComparison.Ordinal)
                || pr.Name.Contains("沙", StringComparison.Ordinal)
                || pr.Name.Contains("饥荒", StringComparison.Ordinal)
                || pr.Name.Contains("战", StringComparison.Ordinal)
                || pr.Name.Contains("轰炸", StringComparison.Ordinal))
            {
                return GetPreset(BiomeThemeKind.DesertArid);
            }

            if (pr.FireHeat >= 0.55f
                || pr.Name.Contains("火山", StringComparison.Ordinal)
                || pr.Name.Contains("熔岩", StringComparison.Ordinal)
                || pr.Name.Contains("核", StringComparison.Ordinal)
                || pr.Name.Contains("陨石", StringComparison.Ordinal))
            {
                return GetPreset(BiomeThemeKind.ScorchedAsh);
            }

            if (pr.ToxicBio >= 0.50f || pr.BioMutation >= 0.50f
                || pr.Name.Contains("瘟疫", StringComparison.Ordinal)
                || pr.Name.Contains("孢子", StringComparison.Ordinal)
                || pr.Name.Contains("毒", StringComparison.Ordinal)
                || pr.Name.Contains("酸", StringComparison.Ordinal))
            {
                return GetPreset(BiomeThemeKind.ToxicBlight);
            }
        }

        // 经典灾害兜底匹配
        for (int i = 0; i < disasters.Count; i++)
        {
            switch (disasters[i])
            {
                case WarBombingModule:
                    return GetPreset(BiomeThemeKind.DesertArid);
                case AlienInvasionModule:
                    return GetPreset(BiomeThemeKind.IonStorm);
                case FireDisasterModule:
                    return GetPreset(BiomeThemeKind.ScorchedAsh);
                case PlagueDisasterModule:
                case ZombieDisasterModule:
                    return GetPreset(BiomeThemeKind.ToxicBlight);
            }
        }

        return GetPreset(BiomeThemeKind.Temperate);
    }

    public static BiomeThemeProfile GetPreset(BiomeThemeKind kind) => kind switch
    {
        BiomeThemeKind.BlizzardSnow => new BiomeThemeProfile(
            Kind: kind,
            DisplayLabel: "极寒雪原",
            DesaturationAmount: 0.34f,
            WeatherTint: new RgbColor(0.84f, 0.90f, 0.97f),
            WeatherTintStrength: 0.28f,
            GroundBaseA: new RgbColor(0.78f, 0.82f, 0.86f),
            GroundBaseB: new RgbColor(0.60f, 0.65f, 0.71f),
            CoverColor: new RgbColor(0.90f, 0.93f, 0.97f),
            WorldCoverAmount: 0.72f,
            SkyTop: new RgbColor(0.70f, 0.76f, 0.82f),
            SkyHorizon: new RgbColor(0.74f, 0.79f, 0.84f),
            FogColor: new RgbColor(0.74f, 0.79f, 0.84f),
            FogDensity: 0.00045f,
            SunColor: new RgbColor(0.94f, 0.97f, 1.00f),
            SunEnergy: 1.15f,
            AmbientEnergy: 0.72f),

        BiomeThemeKind.DesertArid => new BiomeThemeProfile(
            Kind: kind,
            DisplayLabel: "沙海戈壁",
            DesaturationAmount: 0.30f,
            WeatherTint: new RgbColor(0.92f, 0.80f, 0.64f),
            WeatherTintStrength: 0.28f,
            GroundBaseA: new RgbColor(0.78f, 0.64f, 0.46f),
            GroundBaseB: new RgbColor(0.60f, 0.47f, 0.34f),
            CoverColor: new RgbColor(0.84f, 0.72f, 0.54f),
            WorldCoverAmount: 0.46f,
            SkyTop: new RgbColor(0.66f, 0.53f, 0.44f),
            SkyHorizon: new RgbColor(0.68f, 0.55f, 0.46f),
            FogColor: new RgbColor(0.68f, 0.55f, 0.46f),
            FogDensity: 0.00042f,
            SunColor: new RgbColor(1.00f, 0.86f, 0.68f),
            SunEnergy: 1.30f,
            AmbientEnergy: 0.64f),

        BiomeThemeKind.ScorchedAsh => new BiomeThemeProfile(
            Kind: kind,
            DisplayLabel: "灰烬焦土",
            DesaturationAmount: 0.33f,
            WeatherTint: new RgbColor(0.76f, 0.62f, 0.54f),
            WeatherTintStrength: 0.26f,
            GroundBaseA: new RgbColor(0.42f, 0.36f, 0.32f),
            GroundBaseB: new RgbColor(0.28f, 0.24f, 0.22f),
            CoverColor: new RgbColor(0.40f, 0.36f, 0.34f),
            WorldCoverAmount: 0.42f,
            SkyTop: new RgbColor(0.42f, 0.36f, 0.34f),
            SkyHorizon: new RgbColor(0.45f, 0.38f, 0.35f),
            FogColor: new RgbColor(0.45f, 0.38f, 0.35f),
            FogDensity: 0.00044f,
            SunColor: new RgbColor(1.00f, 0.76f, 0.52f),
            SunEnergy: 1.22f,
            AmbientEnergy: 0.58f),

        BiomeThemeKind.ToxicBlight => new BiomeThemeProfile(
            Kind: kind,
            DisplayLabel: "枯萎疫土",
            DesaturationAmount: 0.31f,
            WeatherTint: new RgbColor(0.72f, 0.74f, 0.60f),
            WeatherTintStrength: 0.24f,
            GroundBaseA: new RgbColor(0.46f, 0.46f, 0.34f),
            GroundBaseB: new RgbColor(0.32f, 0.33f, 0.24f),
            CoverColor: new RgbColor(0.50f, 0.52f, 0.38f),
            WorldCoverAmount: 0.30f,
            SkyTop: new RgbColor(0.48f, 0.47f, 0.38f),
            SkyHorizon: new RgbColor(0.50f, 0.49f, 0.40f),
            FogColor: new RgbColor(0.50f, 0.49f, 0.40f),
            FogDensity: 0.00042f,
            SunColor: new RgbColor(0.95f, 0.90f, 0.74f),
            SunEnergy: 1.12f,
            AmbientEnergy: 0.62f),

        BiomeThemeKind.IonStorm => new BiomeThemeProfile(
            Kind: kind,
            DisplayLabel: "磁暴寒铁",
            DesaturationAmount: 0.30f,
            WeatherTint: new RgbColor(0.68f, 0.72f, 0.84f),
            WeatherTintStrength: 0.26f,
            GroundBaseA: new RgbColor(0.40f, 0.42f, 0.48f),
            GroundBaseB: new RgbColor(0.28f, 0.30f, 0.36f),
            CoverColor: new RgbColor(0.50f, 0.53f, 0.62f),
            WorldCoverAmount: 0.26f,
            SkyTop: new RgbColor(0.36f, 0.37f, 0.46f),
            SkyHorizon: new RgbColor(0.39f, 0.40f, 0.49f),
            FogColor: new RgbColor(0.39f, 0.40f, 0.49f),
            FogDensity: 0.00042f,
            SunColor: new RgbColor(0.84f, 0.88f, 1.00f),
            SunEnergy: 1.06f,
            AmbientEnergy: 0.60f),

        _ => new BiomeThemeProfile(
            Kind: BiomeThemeKind.Temperate,
            DisplayLabel: "日落桃金影棚",
            DesaturationAmount: 0.27f,
            WeatherTint: new RgbColor(0.94f, 0.79f, 0.66f),
            WeatherTintStrength: 0.20f,
            GroundBaseA: new RgbColor(0.76f, 0.62f, 0.46f),
            GroundBaseB: new RgbColor(0.44f, 0.44f, 0.30f),
            CoverColor: new RgbColor(0.84f, 0.70f, 0.54f),
            WorldCoverAmount: 0.14f,
            SkyTop: new RgbColor(0.78f, 0.57f, 0.46f),
            SkyHorizon: new RgbColor(0.78f, 0.57f, 0.46f),
            FogColor: new RgbColor(0.78f, 0.57f, 0.46f),
            FogDensity: 0.00032f,
            SunColor: new RgbColor(1.00f, 0.80f, 0.58f),
            SunEnergy: 1.38f,
            AmbientEnergy: 0.66f)
    };

    /// <summary>
    /// 计算低饱和度 + 灾种气候色偏后的风化颜色（消除鲜艳塑料玩具与写实泥雪地的割裂感）
    /// </summary>
    public static RgbColor ApplyWeathering(RgbColor source, BiomeThemeProfile theme)
    {
        float lum = source.R * 0.299f + source.G * 0.587f + source.B * 0.114f;
        float desat = Math.Clamp(theme.DesaturationAmount, GlobalDesaturationMin, GlobalDesaturationMax);
        float r = source.R + (lum - source.R) * desat;
        float g = source.G + (lum - source.G) * desat;
        float b = source.B + (lum - source.B) * desat;

        float t = Math.Clamp(theme.WeatherTintStrength, 0f, 0.55f);
        r = r + (r * theme.WeatherTint.R - r) * t;
        g = g + (g * theme.WeatherTint.G - g) * t;
        b = b + (b * theme.WeatherTint.B - b) * t;
        return new RgbColor(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));
    }
}

/// <summary>
/// 有界环形复用池（确保永久弹坑 <= 100 与碎石 <= 400 零内存/帧率泄漏）
/// </summary>
public sealed class BoundedRingBuffer<T>
{
    private readonly T[] _items;
    private int _writeCursor;

    public int Capacity => _items.Length;
    public int Count { get; private set; }
    public int TotalWritten { get; private set; }

    public BoundedRingBuffer(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _items = new T[capacity];
    }

    public int Push(T item)
    {
        int slot = _writeCursor;
        _items[slot] = item;
        _writeCursor = (_writeCursor + 1) % _items.Length;
        if (Count < _items.Length) Count++;
        TotalWritten++;
        return slot;
    }

    public T this[int index] => _items[index];

    public void Clear()
    {
        Array.Clear(_items, 0, _items.Length);
        _writeCursor = 0;
        Count = 0;
        TotalWritten = 0;
    }
}
