namespace Core.Simulation.Config;

public enum WorldPreset
{
    SmallTown,
    MediumCity,
    LargeMetropolis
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
    /// 创建全员独立真 AI 人格小镇配置（默认 50 位独立灵魂，适配本地 Qwen4-35B-A3B 全员公平轮询）
    /// </summary>
    public static WorldScaleConfig CreatePureAiTown(int populationCount = 50, int seed = 42, int maxKols = 5)
    {
        int pop = Math.Clamp(populationCount, 12, 80);
        int vehicles = Math.Clamp((int)MathF.Round(pop * 0.48f), 8, 36);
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
            CountdownHours = 24f,
            PostDisasterHours = 16f,
            MaxKols = Math.Clamp(maxKols, 1, 15),
            PureAiMode = true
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
