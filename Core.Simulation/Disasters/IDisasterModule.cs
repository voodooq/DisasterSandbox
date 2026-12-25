using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Traffic;

namespace Core.Simulation.Disasters;

public enum DisasterVfxType : byte
{
    BombExplosion = 0,
    OrbitalBeam = 1,
    ShockRing = 2,
    ToxicPlume = 3,
    MeteorImpact = 4,
    LightningArc = 5
}

public readonly record struct DisasterVfxEvent(
    DisasterVfxType Type,
    float X,
    float Z,
    float Radius,
    float Intensity
);

public enum NewsAlertSeverity : byte
{
    Info = 0,     // 外交结盟 / KOL 涌现
    Warning = 1,  // KOL 互相陷害 / 势力断粮叛逃
    Critical = 2  // 黑天鹅意外反转（风向剧变烧山 / 营地爆疫 / 流弹误炸 / 尸变反扑 / 外星洗地）
}

public readonly record struct NewsAlertEvent(
    NewsAlertSeverity Severity,
    string Headline,
    float WorldX,
    float WorldZ
);

/// <summary>
/// 全城实时广场动态类型：死亡/尸变、争斗/抢粮/暗算、结盟/站队、工具/资料馆里程碑
/// </summary>
public enum WorldFeedKind : byte
{
    Death = 0,
    Conflict = 1,
    Alliance = 2,
    Milestone = 3
}

/// <summary>
/// 同步渲染至底部互动广场并按硬截断窗口反馈给其他 AI 大脑的全城实时事件
/// </summary>
public sealed record WorldFeedEvent(
    WorldFeedKind Kind,
    string StickerId,
    string Text,
    int PrimaryNpcId,
    float WorldX,
    float WorldZ,
    float SimHour
);

public sealed class WorldGridState
{
    public int Resolution { get; }
    public float MapSize { get; }
    public float CellSize { get; }

    public float[] Fuel { get; }
    public float[] FireIntensity { get; }
    public float[] SmokeDensity { get; }
    public float[] PathogenDensity { get; }
    /// <summary>
    /// 通用动态异变环境场（[0,1]：暴风雪/酸雨/毒气/辐射/地震尘霾/地磁风暴等动态灾难的空间覆盖强度）
    /// </summary>
    public float[] AnomalyHazard { get; }
    public float AnomalyColorR { get; set; } = 0.36f;
    public float AnomalyColorG { get; set; } = 0.84f;
    public float AnomalyColorB { get; set; } = 0.96f;
    public float[] NoiseDensity { get; }
    public float[] ThermalDensity { get; }

    /// <summary>
    /// 瞬时视觉事件队列（炮弹爆炸、燃气殉爆、外星轨道光束），供表现层消费生成高动态 3D 特效
    /// </summary>
    public List<DisasterVfxEvent> PendingVfxEvents { get; } = new(16);

    /// <summary>
    /// 突发意外与 KOL 外交权谋快讯队列，供表现层顶部横幅实时播报
    /// </summary>
    public List<NewsAlertEvent> PendingNewsAlerts { get; } = new(16);

    public WorldGridState(WorldScaleConfig config, Random rng)
    {
        Resolution = config.GridResolution;
        MapSize = config.MapSizeMeters;
        CellSize = config.CellSizeMeters;
        int n = Resolution * Resolution;

        Fuel = new float[n];
        FireIntensity = new float[n];
        SmokeDensity = new float[n];
        PathogenDensity = new float[n];
        AnomalyHazard = new float[n];
        NoiseDensity = new float[n];
        ThermalDensity = new float[n];

        float half = MapSize * 0.5f;
        for (int gz = 0; gz < Resolution; gz++)
        {
            for (int gx = 0; gx < Resolution; gx++)
            {
                int idx = gz * Resolution + gx;
                float wz = -half + (gz + 0.5f) * CellSize;
                // 北部山脉保留稀疏山林燃料（0.20~0.35），不再是绝对无敌防火罩——遭遇风向剧变飞火时同样会起山火！
                Fuel[idx] = wz <= -half * 0.64f
                    ? (0.20f + (float)rng.NextDouble() * 0.16f)
                    : (0.55f + (float)rng.NextDouble() * 0.45f);
            }
        }
    }

    public int ToCellIndex(float x, float z)
    {
        float half = MapSize * 0.5f;
        int gx = Math.Clamp((int)((x + half) / CellSize), 0, Resolution - 1);
        int gz = Math.Clamp((int)((z + half) / CellSize), 0, Resolution - 1);
        return gz * Resolution + gx;
    }

    public (float x, float z) CellToWorldCenter(int cellIndex)
    {
        int gx = cellIndex % Resolution;
        int gz = cellIndex / Resolution;
        float half = MapSize * 0.5f;
        return (-half + (gx + 0.5f) * CellSize, -half + (gz + 0.5f) * CellSize);
    }

    public float SampleHazardAt(float x, float z)
    {
        int idx = ToCellIndex(x, z);
        return MathF.Max(
            MathF.Max(FireIntensity[idx], AnomalyHazard[idx] * 0.90f),
            MathF.Max(SmokeDensity[idx] * 0.65f, PathogenDensity[idx] * 0.55f));
    }
}

/// <summary>
/// 统一可插拔多灾难接口：支持单灾难或双灾难/多灾难叠加运行
/// </summary>
public interface IDisasterModule
{
    string Name { get; }
    bool IsActive { get; }
    string CoverageSummary => "常规随机扩散";
    string MechanicBrief => Name;
    float EstimatedCoveragePercent => 50f;

    void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour);
    void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour);
    void OnGridTick(WorldGridState grid, float dtSec);
    void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec);
    void OnEntityTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float dtSec, float simHour, Random rng);
}
