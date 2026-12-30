using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Traffic;

namespace Core.Simulation.Disasters;

/// <summary>
/// 随机化外星人入侵模块：
/// - 取消北山营地热源与伤害免死特权：哪个 KOL 把上百人扎堆带到同一个避难营地，
///   该营地立即成为全图最亮热源靶心，引来 420m 轨道光束精准洗地！
/// </summary>
public sealed class AlienInvasionModule : IDisasterModule
{
    public string Name => "外星人入侵";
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

    private bool _engineerAlerted;
    private bool _mothershipRevealed;
    private float _strikeCooldownSec;
    private bool _campBeamAlertSent;

    public void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour)
    {
        if (!_engineerAlerted && remainingHours <= 18f)
        {
            _engineerAlerted = true;
            for (int i = 0; i < npcs.Count; i++)
                if (npcs[i].Role == AgentRole.Engineer)
                    BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 0.70f, simHour);
        }

        if (!_mothershipRevealed && remainingHours <= 1.0f)
        {
            _mothershipRevealed = true;
            for (int i = 0; i < npcs.Count; i++)
            {
                BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 1.0f, simHour);
                npcs[i].Panic = Math.Clamp(npcs[i].Panic + 0.55f, 0f, 1f);
                npcs[i].PushMemory(simHour, "目击外星巨舰遮蔽城市天空，全城陷入终极恐慌", 1.0f);
            }
        }
    }

    public void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour)
    {
        if (IsActive) return;
        IsActive = true;
        _strikeCooldownSec = 1.5f;
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Critical,
            "🛸 外星巨舰启动热源扫描：任何高密度聚集区（含避难营地）都将沦为轨道光束靶心！",
            0f, 0f));
    }

    public void OnGridTick(WorldGridState grid, float dtSec)
    {
        if (!IsActive) return;
        Array.Clear(grid.ThermalDensity, 0, grid.ThermalDensity.Length);
    }

    public void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec)
    {
        if (!IsActive) return;
        if (_strikeCooldownSec > 0.25f) return;

        RoadEdge? hottest = null;
        float maxLoad = 6f;
        for (int i = 0; i < roadGraph.Edges.Count; i++)
        {
            var e = roadGraph.Edges[i];
            if (e.Integrity > 0.1f && e.CurrentLoad > maxLoad)
            {
                maxLoad = e.CurrentLoad;
                hottest = e;
            }
        }

        if (hottest != null)
        {
            hottest.Integrity = 0f;
            hottest.Blockage = 0.96f;
        }
    }

    public void OnEntityTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float dtSec, float simHour, Random rng)
    {
        if (!IsActive) return;

        // 1. 统计全图真实热源（取消北山营地免死折扣！越扎堆越危险！）
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive) continue;
            int idx = grid.ToCellIndex(n.X, n.Z);
            // 固守掩体内略降热源信号(0.55)，露天聚集(含拥挤营地)全额暴露(1.0)
            grid.ThermalDensity[idx] += n.CurrentAction == ActionType.FortifyShelter ? 0.55f : 1.0f;
        }
        for (int i = 0; i < vehicles.Count; i++)
        {
            var v = vehicles[i];
            if (v.IsAbandoned) continue;
            int idx = grid.ToCellIndex(v.X, v.Z);
            grid.ThermalDensity[idx] += 3.5f;
        }

        // 2. 随机周期发射轨道光束：1 束锁定全图最热聚集点，1 束带随机扫描扰动防止单点死刷
        float alienScale = Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * _intensityBoostMultiplier;
        _strikeCooldownSec -= dtSec;
        if (_strikeCooldownSec > 0f) return;
        _strikeCooldownSec = (8.5f + (float)rng.NextDouble() * 4.5f) / MathF.Max(0.50f, alienScale);

        int top1 = -1, top2 = -1;
        float max1 = 3.5f, max2 = 3.5f;
        for (int idx = 0; idx < grid.ThermalDensity.Length; idx++)
        {
            // 加入轻度随机热感噪声，使打击顺序具备随机悬念
            float th = grid.ThermalDensity[idx] * (0.85f + (float)rng.NextDouble() * 0.30f);
            if (th > max1)
            {
                max2 = max1; top2 = top1;
                max1 = th; top1 = idx;
            }
            else if (th > max2)
            {
                max2 = th; top2 = idx;
            }
        }

        ExecuteOrbitalBeam(grid, npcs, vehicles, top1, simHour);
        ExecuteOrbitalBeam(grid, npcs, vehicles, top2, simHour);
    }

    private void ExecuteOrbitalBeam(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, int targetCell, float simHour)
    {
        if (targetCell < 0) return;
        var (tx, tz) = grid.CellToWorldCenter(targetCell);
        grid.FireIntensity[targetCell] = 0.85f;
        grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.OrbitalBeam, tx, tz, grid.CellSize * 1.5f, 1.0f));

        if (tz <= -grid.MapSize * 0.32f && !_campBeamAlertSent)
        {
            _campBeamAlertSent = true;
            grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Critical,
                "⚠️ 意外反转：外星巨舰锁定北山高热源聚集营地，420m 轨道光束直接洗地！",
                tx, tz));
        }

        float blastR2 = (grid.CellSize * 1.45f) * (grid.CellSize * 1.45f);
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive || n.HasEscapedRegion) continue;
            float d2 = (n.X - tx) * (n.X - tx) + (n.Z - tz) * (n.Z - tz);
            if (d2 <= blastR2)
            {
                // 取消安全区低伤特权，依靠自建地下防空洞、掩体固守或自制防爆/隔热护盾有效减伤
                float dmg = (n.CurrentAction == ActionType.FortifyShelter ? 0.50f : 0.88f) * Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * _intensityBoostMultiplier;
                if (n.ActiveShelterBlastMitigation > 0.05f)
                    dmg *= MathF.Max(0.16f, 1f - n.ActiveShelterBlastMitigation);
                float shield = n.ActiveBlastShield;
                if (shield > 0.1f && n.EquippedTool != null)
                {
                    dmg *= MathF.Max(0.28f, 1f - shield * 0.65f);
                    n.EquippedTool.Durability = MathF.Max(0f, n.EquippedTool.Durability - 0.22f);
                    n.ToolSavesCount++;
                }
                n.Health -= n.ScaleIncomingDamage(dmg);
                if (n.Health <= 0f)
                {
                    n.Health = 0f;
                    n.CurrentAction = ActionType.Dead;
                    n.CauseOfDeath = DeathCause.AlienStrike;
                    n.PushMemory(simHour, n.InSafeZone ? "在扎堆的北山营地遭到外星轨道光束精准洗地遇难" : "处于高热源聚集区遭到外星轨道光束打击遇难", 1.0f);
                }
            }
        }

        // 高热源载具在轨道光束打击下极易油箱殉爆（1.35x 波及范围）
        float vehicleBlastR2 = blastR2 * 1.82f;
        for (int vIdx = 0; vIdx < vehicles.Count; vIdx++)
        {
            var v = vehicles[vIdx];
            if (v.IsDestroyed) continue;
            float vd2 = (v.X - tx) * (v.X - tx) + (v.Z - tz) * (v.Z - tz);
            if (vd2 > vehicleBlastR2) continue;

            v.IsDestroyed = true;
            v.IsAbandoned = true;
            v.Fuel = 0f;
            v.CurrentSpeedMps = 0f;
            grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, v.X, v.Z, grid.CellSize * 1.15f, 0.95f));

            for (int pIdx = 0; pIdx < v.PassengerIds.Count; pIdx++)
            {
                int pid = v.PassengerIds[pIdx];
                if (pid < 0 || pid >= npcs.Count) continue;
                var p = npcs[pid];
                p.VehicleId = null;
                if (!p.IsAlive) continue;
                p.Health -= p.ScaleIncomingDamage(0.92f);
                if (p.Health <= 0f)
                {
                    p.Health = 0f;
                    p.CurrentAction = ActionType.Dead;
                    p.CauseOfDeath = DeathCause.AlienStrike;
                    p.PushMemory(simHour, "所乘车辆被外星轨道光束引爆油箱遇难", 1.0f);
                }
                else
                {
                    p.WalkEdgeId = -1;
                    p.Panic = 1.0f;
                    p.PushMemory(simHour, "车辆遭轨道光束引爆瞬间带伤跳车！", 0.95f);
                }
            }
            v.PassengerIds.Clear();
        }
    }
}
