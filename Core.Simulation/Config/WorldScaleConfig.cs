using Core.Simulation.Agents;

namespace Core.Simulation.Config;

public enum WorldPreset
{
    SmallTown,
    MediumCity,
    LargeMetropolis
}

/// <summary>
/// 灾难烈度下限/模式预设：从物理生成源头控制覆幅、伤害维度峰值与超级单灾/双灾比例，
/// 让 CrisisComplexityCalculator.Evaluate() 真实自然地落入目标档位（零假标签抬档）。
/// </summary>
public enum DisasterIntensityPreset : byte
{
    HighRiskApocalypse = 0, // 高危末日（仅 Ⅲ~Ⅳ 级 · 默认）
    AbyssTier4 = 1,         // 灭世深渊（固定 Ⅳ 级）
    StandardEvolution = 2,  // 标准演化（Ⅱ~Ⅳ 级，无 Ⅰ 级）
    FullRandom = 3          // 全谱随机（Ⅰ~Ⅳ 级）
}

/// <summary>
/// 可调世界规模与模拟运行参数配置（1 单位 = 1 米，与真实建筑/人车尺寸保持 1:1 比例）
/// </summary>
public sealed class WorldScaleConfig
{
    public WorldPreset Preset { get; init; } = WorldPreset.MediumCity;
    public int Seed { get; init; } = 42;
    public float MapSizeMeters { get; init; } = 960f;
    public int PopulationCount { get; init; } = 1000;
    public int VehicleCount { get; init; } = 200;
    public float SpatialBucketSize { get; init; } = 24f;
    public int GridResolution { get; init; } = 32;
    public float CellSizeMeters => MapSizeMeters / Math.Max(1, GridResolution);
    public int NavigationResolution { get; init; } = 128;
    public float CountdownHours { get; init; } = 24f;
    public float PostDisasterHours { get; init; } = 16f;
    /// <summary>
    /// 每局自动涌现的最大 KOL 数量上限（可配置，默认不超过 5 人）
    /// </summary>
    public int MaxKols { get; set; } = 5;
    /// <summary>
    /// 纯 AI 独立人格模式：彻底关闭 Utility AI 数学公式、概率洗脑与随机外交，
    /// 每一位 NPC 的人格、行动选择、KOL 崛起、站队追随、外交权谋与武器发明 100% 由 AI 大脑亲自生成！
    /// </summary>
    public bool PureAiMode { get; set; } = false;
    /// <summary>
    /// 本局灾难烈度下限/模式预设（默认：高危末日，仅 Ⅲ~Ⅳ 级，含 50% 超级单灾 + 50% 双灾复合）
    /// </summary>
    public DisasterIntensityPreset IntensityPreset { get; set; } = DisasterIntensityPreset.HighRiskApocalypse;
    /// <summary>
    /// 第二期「暗流」隐藏破坏者（内奸）模式开关（默认关闭，纯净协作）
    /// </summary>
    public SaboteurMode SaboteurMode { get; set; } = SaboteurMode.Off;
    /// <summary>
    /// 可选特定性格 POV 主角原型（默认 None 群像，不破坏既有纯群像测试）
    /// </summary>
    public Narrative.ProtagonistArchetype PovArchetype { get; set; } = Narrative.ProtagonistArchetype.None;
    /// <summary>
    /// 直播观演模式开关（默认 false，确保无头/科研基准局完全不受影响；开启后启用紧凑 20 分钟节奏与协作提速）
    /// </summary>
    public bool LiveBroadcastMode { get; set; } = false;
    /// <summary>
    /// 灾前倒计时时间倍率（默认 1.0；直播模式下通过 ResolvePreDisasterTimeScale 解析 LIVE_PRE_DISASTER_TIME_SCALE，默认 2.5，钳位 [0.5, 5.0]）
    /// </summary>
    public float PreDisasterTimeScale { get; set; } = 1.0f;
    /// <summary>
    /// 灾爆后高潮阶段目标现实分钟数（默认 0=禁用，保持无头/科研基准局原样；直播模式下默认 5.0，钳位 [2.0, 15.0]）
    /// </summary>
    public float PostDisasterTargetMinutes { get; set; } = 0f;

    public const float DefaultLivePreDisasterTimeScale = 2.5f;
    public const float MinPreDisasterTimeScale = 0.5f;
    public const float MaxPreDisasterTimeScale = 5.0f;
    public const float DefaultLivePostDisasterTargetMinutes = 5.0f;
    public const float MinPostDisasterTargetMinutes = 2.0f;
    public const float MaxPostDisasterTargetMinutes = 15.0f;

    /// <summary>
    /// 解析 LIVE_PRE_DISASTER_TIME_SCALE 环境变量：
    /// 直播模式默认 2.5，非直播无头/科研模式默认 1.0，有效数值严格钳位 [0.5, 5.0]。
    /// </summary>
    public static float ResolvePreDisasterTimeScale(bool isLiveMode, string? rawOverride = null)
    {
        float fallback = isLiveMode ? DefaultLivePreDisasterTimeScale : 1.0f;
        if (string.IsNullOrWhiteSpace(rawOverride))
            return fallback;
        if (!float.TryParse(rawOverride.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsed)
            || float.IsNaN(parsed) || float.IsInfinity(parsed))
        {
            return fallback;
        }
        return Math.Clamp(parsed, MinPreDisasterTimeScale, MaxPreDisasterTimeScale);
    }

    /// <summary>
    /// 解析 LIVE_POST_DISASTER_TARGET_MINUTES 环境变量：
    /// 直播模式默认 5.0（钳位 [2.0, 15.0]）；非直播无头/科研模式默认 0（禁用，保持原有基准行为）。
    /// </summary>
    public static float ResolvePostDisasterTargetMinutes(bool isLiveMode, string? rawOverride = null)
    {
        float fallback = isLiveMode ? DefaultLivePostDisasterTargetMinutes : 0f;
        if (string.IsNullOrWhiteSpace(rawOverride))
            return fallback;
        if (!float.TryParse(rawOverride.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsed)
            || float.IsNaN(parsed) || float.IsInfinity(parsed) || parsed <= 0f)
        {
            return fallback;
        }
        return Math.Clamp(parsed, MinPostDisasterTargetMinutes, MaxPostDisasterTargetMinutes);
    }
    /// <summary>
    /// P1 B 层空档表演开关（默认开启）：仅写 VisualOffset/VisualHeading/VisualPose，严禁修改逻辑坐标与世界状态；
    /// 科研基准局可设为 false 一键关闭。
    /// </summary>
    public bool EnableIdlePerformance { get; set; } = true;

    /// <summary>
    /// 创建全员独立真 AI 人格小镇配置（默认 50 位独立灵魂，适配本地 Qwen4-35B-A3B 全员公平轮询）
    /// </summary>
    public static WorldScaleConfig CreatePureAiTown(
        int populationCount = 50,
        int seed = 42,
        int maxKols = 5,
        DisasterIntensityPreset intensityPreset = DisasterIntensityPreset.HighRiskApocalypse,
        SaboteurMode saboteurMode = SaboteurMode.Off)
    {
        int pop = Math.Clamp(populationCount, 10, 80);
        int vehicles = Math.Clamp((int)MathF.Round(pop * 0.62f), 12, 36);
        return new WorldScaleConfig
        {
            Preset = WorldPreset.SmallTown,
            Seed = seed,
            MapSizeMeters = 580f,
            PopulationCount = pop,
            VehicleCount = vehicles,
            SpatialBucketSize = 20f,
            GridResolution = 24,
            NavigationResolution = 96,
            CountdownHours = 28f,
            PostDisasterHours = 16f,
            MaxKols = Math.Clamp(maxKols, 1, 15),
            PureAiMode = true,
            IntensityPreset = intensityPreset,
            SaboteurMode = saboteurMode
        };
    }

    public static WorldScaleConfig FromPreset(WorldPreset preset, int seed = 42, int maxKols = 5) => preset switch
    {
        WorldPreset.SmallTown => new WorldScaleConfig
        {
            Preset = preset,
            Seed = seed,
            MapSizeMeters = 640f,
            PopulationCount = 350,
            VehicleCount = 70,
            SpatialBucketSize = 20f,
            GridResolution = 24,
            NavigationResolution = 96,
            CountdownHours = 24f,
            PostDisasterHours = 16f,
            MaxKols = Math.Clamp(maxKols, 1, 15)
        },
        WorldPreset.LargeMetropolis => new WorldScaleConfig
        {
            Preset = preset,
            Seed = seed,
            MapSizeMeters = 1440f,
            PopulationCount = 3000,
            VehicleCount = 500,
            SpatialBucketSize = 32f,
            GridResolution = 48,
            NavigationResolution = 128,
            // 放宽倒计时以匹配 1.44km 大都会区的真实步行撤离距离
            CountdownHours = 30f,
            PostDisasterHours = 18f,
            MaxKols = Math.Clamp(maxKols, 1, 15)
        },
        _ => new WorldScaleConfig
        {
            Preset = WorldPreset.MediumCity,
            Seed = seed,
            MapSizeMeters = 960f,
            PopulationCount = 1000,
            VehicleCount = 200,
            SpatialBucketSize = 24f,
            GridResolution = 32,
            NavigationResolution = 128,
            CountdownHours = 24f,
            PostDisasterHours = 16f,
            MaxKols = Math.Clamp(maxKols, 1, 15)
        }
    };
}
