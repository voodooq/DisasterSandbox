using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Traffic;

namespace Core.Simulation.Disasters;

/// <summary>
/// 随机化城市特大火灾模块：
/// - 开局随机 1~2 处起火方位 + 360° 随机风向；
/// - 灾后随机突发“风向剧变 + 飞火跨区引燃北山避难林区”，打破躲在北山绝对安全的套路！
/// </summary>
public sealed class FireDisasterModule : IDisasterModule
{
    public string Name => "城市特大火灾";
    public bool IsActive { get; private set; }
    public float HazardIntensityScale { get; set; } = 1.0f;
    public float EstimatedCoveragePercent => _boostedCoveragePercent;
    public float SeverityWeightSum => 1.8f * _intensityBoostMultiplier;
    private float _boostedCoveragePercent = 62f;
    private float _intensityBoostMultiplier = 1.0f;

    public void ApplyIntensityBoost(float coveragePercent, float intensityMultiplier)
    {
        _boostedCoveragePercent = Math.Clamp(coveragePercent, 50f, 96f);
        _intensityBoostMultiplier = Math.Clamp(intensityMultiplier, 1.0f, 1.75f);
    }

    private float _windX;
    private float _windZ;
    private bool _windInitialized;
    private bool _sent18h;
    private bool _sent12h;
    private bool _sent4h;
    private float _windShiftCooldownSec;
    private int _spotFireCount;

    public FireDisasterModule(float? fixedWindX = null, float? fixedWindZ = null)
    {
        if (fixedWindX.HasValue && fixedWindZ.HasValue)
        {
            _windX = fixedWindX.Value;
            _windZ = fixedWindZ.Value;
            _windInitialized = true;
        }
    }

    public void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour)
    {
        if (!_sent18h && remainingHours <= 18f)
        {
            _sent18h = true;
            for (int i = 0; i < npcs.Count; i++)
                BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.OfficialBroadcast, 0.72f, simHour);
        }

        if (!_sent12h && remainingHours <= 12f)
        {
            _sent12h = true;
            for (int i = 0; i < npcs.Count; i++)
                BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.OfficialBroadcast, 0.85f, simHour);
        }

        if (!_sent4h && remainingHours <= 4f)
        {
            _sent4h = true;
            // 随机部分居民目击浓烟异象
            int stride = 3;
            for (int i = 0; i < npcs.Count; i += stride)
                BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 0.92f, simHour);
        }
    }

    public void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour)
    {
        if (IsActive) return;
        IsActive = true;

        int detSeed = ComputeDeterministicSeed(grid, npcs);
        var rng = new Random(detSeed);

        float windSpeed = 6.0f + (float)rng.NextDouble() * 11.5f; // 6 ~ 17.5 m/s 真实风速
        if (!_windInitialized)
        {
            float angle = (float)(rng.NextDouble() * Math.PI * 2);
            _windX = MathF.Cos(angle);
            _windZ = MathF.Sin(angle);
            _windInitialized = true;
        }
        grid.SetWind(_windX, _windZ, windSpeed);

        string[] ignitionCauses =
        {
            "持续干热雷击劈中老旧变电设施",
            "大风刮断高压电线引燃物流仓库",
            "高温干燥诱发地下燃气管网泄漏爆燃",
            "城郊枯草灌木因人为明火失控引燃",
            "主干道油罐车刮蹭漏油遇火花起火"
        };
        string cause = ignitionCauses[rng.Next(ignitionCauses.Length)];
        grid.IgnitionCauseSummary = cause;

        int r = grid.Resolution;
        int originCount = rng.NextDouble() < 0.35 ? 2 : 1;
        string[] compass = { "城东", "城西", "城南", "城北麓", "老城区边缘" };
        string originLabel = string.Empty;
        float firstWx = 0f, firstWz = 0f;

        for (int o = 0; o < originCount; o++)
        {
            int dir = rng.Next(0, 5);
            (int cx, int cz) = dir switch
            {
                0 => (r - 4, rng.Next(r / 3, r - 5)),
                1 => (3, rng.Next(r / 3, r - 5)),
                2 => (rng.Next(5, r - 5), r - 4),
                3 => (rng.Next(5, r - 5), Math.Max(3, r / 4)),
                _ => (r / 2 + rng.Next(-4, 5), r / 2 + rng.Next(-3, 4))
            };
            var (wx, wz) = grid.CellToWorldCenter(cz * r + cx);
            if (o == 0) { firstWx = wx; firstWz = wz; }
            // 仅点燃 1 格局部真实起火点（不再一下点燃 25 格巨块铺满全屏），让火势沿风向风速真实推进、留出市民观察与躲避窗口！
            grid.IgniteSpot(wx, wz, radiusCells: 1, peakIntensity: 0.92f, minFuel: 0.72f);
            originLabel = string.IsNullOrEmpty(originLabel) ? compass[dir] : $"{originLabel}与{compass[dir]}";
        }

        _windShiftCooldownSec = 42f + (float)rng.NextDouble() * 35f;
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Critical,
            $"🔥 起火警报：{originLabel}因「{cause}」燃起火点！当前{grid.GetWindBrief()}，市民请避开下风口！",
            firstWx, firstWz));
    }

    public void OnGridTick(WorldGridState grid, float dtSec)
    {
        if (!IsActive) return;
        grid.StepWindDrivenFireSpread(dtSec, spreadMultiplier: Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * _intensityBoostMultiplier);
    }

    public void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec)
    {
        if (!IsActive) return;
        for (int i = 0; i < roadGraph.Edges.Count; i++)
        {
            var e = roadGraph.Edges[i];
            var na = roadGraph.Nodes[e.FromNodeId];
            var nb = roadGraph.Nodes[e.ToNodeId];
            int idx = grid.ToCellIndex((na.X + nb.X) * 0.5f, (na.Z + nb.Z) * 0.5f);
            float smoke = grid.SmokeDensity[idx];
            float fire = grid.FireIntensity[idx];
            if (smoke > 0.25f)
                e.VisibilityFactor = MathF.Min(e.VisibilityFactor, 1f - smoke * 0.55f);
            if (fire > 0.75f)
                e.Integrity = MathF.Max(0f, e.Integrity - 0.012f * dtSec);
        }
    }

    public void OnEntityTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float dtSec, float simHour, Random rng)
    {
        if (!IsActive) return;

        // 真实气象演变：局中风向切变 + 沿真实下风向飘落飞火点（绝不搞导演定向空投专炸安全区）
        _windShiftCooldownSec -= dtSec;
        if (_windShiftCooldownSec <= 0f && _spotFireCount < 2)
        {
            _spotFireCount++;
            _windShiftCooldownSec = 70f + (float)rng.NextDouble() * 55f;

            float curAng = MathF.Atan2(_windZ, _windX);
            float deltaAng = (rng.NextDouble() < 0.5 ? 1f : -1f) * (0.75f + (float)rng.NextDouble() * 1.15f);
            _windX = MathF.Cos(curAng + deltaAng);
            _windZ = MathF.Sin(curAng + deltaAng);
            float newSpeed = Math.Clamp(grid.WindSpeedMps + (float)(rng.NextDouble() * 6.0 - 2.5), 4.5f, 20.0f);
            grid.SetWind(_windX, _windZ, newSpeed);

            // 从当前真实活跃强火源顺着下风向 45~90m 处产生自然飞火点
            int hottestIdx = -1;
            float hottestVal = 0.45f;
            for (int c = 0; c < grid.FireIntensity.Length; c++)
            {
                if (grid.FireIntensity[c] > hottestVal)
                {
                    hottestVal = grid.FireIntensity[c];
                    hottestIdx = c;
                }
            }

            if (hottestIdx >= 0)
            {
                var (hx, hz) = grid.CellToWorldCenter(hottestIdx);
                float half = grid.MapSize * 0.45f;
                float hopDist = 45f + (float)rng.NextDouble() * 45f;
                float sx = Math.Clamp(hx + _windX * hopDist + (float)(rng.NextDouble() * 2 - 1) * 16f, -half, half);
                float sz = Math.Clamp(hz + _windZ * hopDist + (float)(rng.NextDouble() * 2 - 1) * 16f, -half, half);
                grid.IgniteSpot(sx, sz, radiusCells: 0, peakIntensity: 0.85f, minFuel: 0.45f);

                grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, sx, sz, grid.CellSize * 0.95f, 0.78f));
                grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                    NewsAlertSeverity.Critical,
                    $"💨 气象风向切变！当前转为{grid.GetWindBrief()}，强风将飞火火星吹落至下风口引燃新火点！",
                    sx, sz));
            }
        }

        float dmgScale = Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * _intensityBoostMultiplier;
        for (int i = 0; i < npcs.Count; i++)
        {
            var npc = npcs[i];
            if (!npc.IsAlive || npc.HasEscapedRegion) continue;
            int idx = grid.ToCellIndex(npc.X, npc.Z);
            float f = grid.FireIntensity[idx];
            float s = grid.SmokeDensity[idx];
            if (f > 0.22f || s > 0.55f)
            {
                float shelterMul = 1f - npc.ActiveShelterFireMitigation;
                npc.Health -= npc.ScaleIncomingDamage((f * 0.036f + s * 0.010f) * shelterMul * dmgScale * dtSec);
                if (npc.Health <= 0f)
                {
                    npc.Health = 0f;
                    npc.CurrentAction = ActionType.Dead;
                    npc.CauseOfDeath = DeathCause.Fire;
                    npc.PushMemory(simHour, "在突变的烈火与浓烟中遇难", 1f);
                }
            }
        }
    }

    private static int ComputeDeterministicSeed(WorldGridState grid, IReadOnlyList<NPCAgent> npcs)
    {
        int h = npcs.Count * 7919 + grid.Resolution * 31;
        if (npcs.Count > 0)
            h ^= (int)(npcs[0].HomeX * 131f) ^ (int)(npcs[0].HomeZ * 977f);
        return h;
    }
}
