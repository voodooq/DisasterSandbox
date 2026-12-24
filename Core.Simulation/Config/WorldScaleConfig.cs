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
