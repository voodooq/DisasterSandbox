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

    // 真实气象风场（统一驱动火势蔓延、飞火落点、3D 浓烟与火星飘向，并同步告知 AI 避开下风口）
    public float WindDirX { get; private set; } = 0.707f;
    public float WindDirZ { get; private set; } = -0.707f;
    public float WindSpeedMps { get; private set; } = 8.5f;
    public bool WindInitialized { get; private set; }
    public string IgnitionCauseSummary { get; set; } = string.Empty;

    private readonly float[] _fireScratch;
    private readonly float[] _smokeScratch;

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
        _fireScratch = new float[n];
        _smokeScratch = new float[n];

        float half = MapSize * 0.5f;
        for (int gz = 0; gz < Resolution; gz++)
        {
            for (int gx = 0; gx < Resolution; gx++)
            {
                int idx = gz * Resolution + gx;
                float wz = -half + (gz + 0.5f) * CellSize;
                // 北部山脉保留稀疏山林燃料（0.20~0.35），不再是绝对无敌防火罩——遭遇顺风飞火时同样会起山火！
                Fuel[idx] = wz <= -half * 0.64f
                    ? (0.20f + (float)rng.NextDouble() * 0.16f)
                    : (0.55f + (float)rng.NextDouble() * 0.45f);
            }
        }
    }

    public void SetWind(float dirX, float dirZ, float speedMps)
    {
        float len = MathF.Sqrt(dirX * dirX + dirZ * dirZ);
        if (len > 0.001f)
        {
            WindDirX = dirX / len;
            WindDirZ = dirZ / len;
        }
        WindSpeedMps = Math.Clamp(speedMps, 2.0f, 24.0f);
        WindInitialized = true;
    }

    public string GetWindBrief()
    {
        // WindDir 表示风吹向（蔓延方向），气象风名取吹来方向
        string spreadTo = VectorToCompass8(WindDirX, WindDirZ);
        string fromDir = VectorToCompass8(-WindDirX, -WindDirZ);
        return $"{fromDir}风{WindSpeedMps:F0}m/s(向{spreadTo}蔓延)";
    }

    private static string VectorToCompass8(float dx, float dz)
    {
        // 地图 +X=东, -X=西, +Z=南, -Z=北
        float ang = MathF.Atan2(dz, dx) * (180f / MathF.PI);
        if (ang < 0f) ang += 360f;
        return ang switch
        {
            < 22.5f or >= 337.5f => "东",
            < 67.5f              => "东南",
            < 112.5f             => "南",
            < 157.5f             => "西南",
            < 202.5f             => "西",
            < 247.5f             => "西北",
            < 292.5f             => "北",
            _                    => "东北"
        };
    }

    /// <summary>
    /// 在真实世界坐标点燃一处局部起火点（圆形柔和衰减，绝不瞬间铺满全屏，留出 NPC 察觉与避险窗口）
    /// </summary>
    public void IgniteSpot(float worldX, float worldZ, int radiusCells = 1, float peakIntensity = 0.90f, float minFuel = 0.65f)
    {
        int centerIdx = ToCellIndex(worldX, worldZ);
        int cx = centerIdx % Resolution;
        int cz = centerIdx / Resolution;

        for (int dz = -radiusCells; dz <= radiusCells; dz++)
        {
            for (int dx = -radiusCells; dx <= radiusCells; dx++)
            {
                float dist = MathF.Sqrt(dx * dx + dz * dz);
                if (radiusCells > 0 && dist > radiusCells + 0.25f) continue;

                int gx = Math.Clamp(cx + dx, 0, Resolution - 1);
                int gz = Math.Clamp(cz + dz, 0, Resolution - 1);
                int idx = gz * Resolution + gx;
                float falloff = radiusCells == 0 ? 1.0f : Math.Clamp(1.0f - dist / (radiusCells + 0.65f), 0.35f, 1.0f);
                FireIntensity[idx] = MathF.Max(FireIntensity[idx], peakIntensity * falloff);
                Fuel[idx] = MathF.Max(Fuel[idx], minFuel * (0.75f + 0.25f * falloff));
                SmokeDensity[idx] = MathF.Max(SmokeDensity[idx], 0.35f * falloff);
            }
        }
    }

    /// <summary>
    /// 统一物理火灾蔓延内核：由真实起火点出发，按风向与风速向顺风邻格推进火线，同时消耗可燃物并在燃尽后自然熄灭成灰烬！
    /// </summary>
    public void StepWindDrivenFireSpread(float dtSec, float spreadMultiplier = 1.0f)
    {
        int r = Resolution;
        int n = FireIntensity.Length;
        Array.Copy(FireIntensity, _fireScratch, n);
        Array.Copy(SmokeDensity, _smokeScratch, n);

        float speedScale = 0.45f + WindSpeedMps / 11.5f; // 4m/s 微风 ~0.8x，12m/s 大风 ~1.5x，20m/s 狂风 ~2.2x
        float baseSpreadRate = 0.0115f * Math.Clamp(spreadMultiplier, 0.35f, 1.6f) * speedScale;

        for (int gz = 0; gz < r; gz++)
        {
            for (int gx = 0; gx < r; gx++)
            {
                int idx = gz * r + gx;
                float f = FireIntensity[idx];
                if (f > 0.04f)
                {
                    // 真实燃料燃烧耗尽：烧完后火焰自动衰退，形成向前推进的真实火线而非全图死亮
                    Fuel[idx] = MathF.Max(0f, Fuel[idx] - (0.0105f + f * 0.0045f) * dtSec);
                    _fireScratch[idx] = Fuel[idx] <= 0.015f
                        ? MathF.Max(0f, f - 0.045f * dtSec)
                        : MathF.Min(1f, f + 0.024f * dtSec);
                    _smokeScratch[idx] = MathF.Min(1f, _smokeScratch[idx] + f * 0.068f * dtSec);

                    if (f < 0.80f && _fireScratch[idx] >= 0.80f && PendingVfxEvents.Count < 6 && ((idx * 31 + (int)(f * 100)) % 9 == 0))
                    {
                        var (wx, wz) = CellToWorldCenter(idx);
                        PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, wx, wz, CellSize * 0.90f, 0.68f));
                    }

                    // 只有成规模火势才向周边格辐射引燃（顺风强推、侧风缓扩、逆风极大受阻）
                    if (f >= 0.22f)
                    {
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dz == 0) continue;
                                int nx = gx + dx, nz = gz + dz;
                                if (nx < 0 || nx >= r || nz < 0 || nz >= r) continue;
                                int nIdx = nz * r + nx;
                                if (Fuel[nIdx] <= 0.05f) continue;

                                float invLen = (dx != 0 && dz != 0) ? 0.70710678f : 1.0f;
                                float dot = (dx * invLen) * WindDirX + (dz * invLen) * WindDirZ;
                                float windBoost = dot > 0f
                                    ? (1.0f + dot * (0.95f + WindSpeedMps * 0.085f))
                                    : MathF.Max(0.06f, 0.24f + dot * 0.20f);
                                float spread = f * Fuel[nIdx] * windBoost * baseSpreadRate * invLen * dtSec;
                                _fireScratch[nIdx] = MathF.Min(1f, _fireScratch[nIdx] + spread);
                            }
                        }
                    }
                }
                else
                {
                    _smokeScratch[idx] = MathF.Max(0f, _smokeScratch[idx] - 0.018f * dtSec);
                }
            }
        }

        Array.Copy(_fireScratch, FireIntensity, n);
        Array.Copy(_smokeScratch, SmokeDensity, n);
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
    /// <summary>
    /// 综合物理伤害维度强度和（供 CrisisComplexityCalculator 诚实评估超级单灾与经典加强灾害烈度）
    /// </summary>
    float SeverityWeightSum => 1.8f;
    /// <summary>
    /// 灾难持续强度倍率（默认 1.0；灾前完成部分危机破解步骤时按连续综合完成度下调至 [0.45, 1.0]，确保前期努力对持续蔓延灾场真实生效）
    /// </summary>
    float HazardIntensityScale { get => 1.0f; set { } }
    /// <summary>
    /// 经典灾难在「高危末日 / 灭世深渊」预设下的真实物理烈度倍率（>=1.0，同步增强覆幅与扩散速度，绝非假标签抬档）
    /// </summary>
    void ApplyIntensityBoost(float coveragePercent, float intensityMultiplier) { }

    void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour);
    void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour);
    void OnGridTick(WorldGridState grid, float dtSec);
    void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec);
    void OnEntityTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float dtSec, float simHour, Random rng);
}
