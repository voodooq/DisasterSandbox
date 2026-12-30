using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Traffic;

namespace Core.Simulation.Disasters;

/// <summary>
/// 随机化战争轰炸模块：
/// - 炮击战线重心随机漂移，随机炸毁主干道；
/// - 取消安全区绝对免伤，每轮有 22% 概率发生流弹误炸/战线推进覆盖北山避难营地；
/// - 留城进入加固掩体（FortifyShelter）获得 72% 极高防炮减伤，与逃难派形成真博弈。
/// </summary>
public sealed class WarBombingModule : IDisasterModule
{
    public string Name => "战争与城区轰炸";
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

    private bool _sentReadiness;
    private bool _sentAirRaidSiren;
    private float _salvoTimerSec;
    private int _bombedBridges;
    private bool _strayCampAlertSent;

    public void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour)
    {
        if (!_sentReadiness && remainingHours <= 20f)
        {
            _sentReadiness = true;
            for (int i = 0; i < npcs.Count; i++)
                BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.OfficialBroadcast, 0.72f, simHour);
        }

        if (!_sentAirRaidSiren && remainingHours <= 3.0f)
        {
            _sentAirRaidSiren = true;
            for (int i = 0; i < npcs.Count; i++)
            {
                BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 0.96f, simHour);
                npcs[i].Panic = Math.Clamp(npcs[i].Panic + 0.35f, 0f, 1f);
                npcs[i].PushMemory(simHour, "防空警报拉响，周边居民急寻掩体或逃离城区", 0.95f);
            }
        }
    }

    public void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour)
    {
        if (IsActive) return;
        IsActive = true;
        _salvoTimerSec = 1.0f;
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Critical,
            "💣 全面空袭与炮击打响：战线剧烈变动，任何露天区域均面临轰炸风险！",
            0f, 0f));
    }

    public void OnGridTick(WorldGridState grid, float dtSec)
    {
        if (!IsActive) return;
        for (int i = 0; i < grid.SmokeDensity.Length; i++)
            grid.SmokeDensity[i] = MathF.Max(0f, grid.SmokeDensity[i] - 0.03f * dtSec);
    }

    public void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec)
    {
        if (!IsActive || _bombedBridges >= 8) return;
        if (_salvoTimerSec > 0.25f) return;

        // 按步次偏移随机破坏主干道，避免每次都炸同一条路
        int start = (_bombedBridges * 17 + 5) % Math.Max(1, roadGraph.Edges.Count);
        for (int offset = 0; offset < roadGraph.Edges.Count; offset++)
        {
            var e = roadGraph.Edges[(start + offset) % roadGraph.Edges.Count];
            if (e.Type == RoadType.Arterial && e.Integrity > 0.1f)
            {
                e.Integrity = 0f;
                e.Blockage = 0.95f;
                _bombedBridges++;
                break;
            }
        }
    }

    public void OnEntityTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float dtSec, float simHour, Random rng)
    {
        if (!IsActive) return;

        float warScale = Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * _intensityBoostMultiplier;
        _salvoTimerSec -= dtSec;
        if (_salvoTimerSec > 0f) return;
        _salvoTimerSec = (5.0f + (float)rng.NextDouble() * 3.0f) / MathF.Max(0.50f, warScale);

        float half = grid.MapSize * 0.5f;
        float blastR2 = (grid.CellSize * 1.85f) * (grid.CellSize * 1.85f);

        // 22% 概率发生黑天鹅意外：远程火炮偏离战线/覆盖北山逃生营地与旷野公路！
        bool strayStrikeOnCamp = rng.NextDouble() < 0.22;
        if (strayStrikeOnCamp && !_strayCampAlertSent)
        {
            _strayCampAlertSent = true;
            grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Critical,
                "⚠️ 意外反转：远程炮火流弹覆盖北山避难高地，无掩体露天营地伤亡惨重！",
                0f, -half * 0.72f));
        }

        for (int s = 0; s < 4; s++)
        {
            float bx, bz;
            if (strayStrikeOnCamp && s < 2)
            {
                // 精准落向北山安全区或出城高速通道
                bx = (float)(rng.NextDouble() * 2 - 1) * half * 0.65f;
                bz = -half * (0.52f + (float)rng.NextDouble() * 0.36f);
            }
            else
            {
                // 全城与郊区随机战线轰炸
                bx = (float)(rng.NextDouble() * 2 - 1) * half * 0.72f;
                bz = (float)(rng.NextDouble() * 1.45 - 0.55) * half;
            }

            int idx = grid.ToCellIndex(bx, bz);
            grid.SmokeDensity[idx] = MathF.Min(1f, grid.SmokeDensity[idx] + 0.70f);
            grid.FireIntensity[idx] = MathF.Min(1f, grid.FireIntensity[idx] + 0.45f);
            grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, bx, bz, grid.CellSize * 1.6f, 1.0f));

            for (int i = 0; i < npcs.Count; i++)
            {
                var n = npcs[i];
                if (!n.IsAlive || n.HasEscapedRegion) continue; // 不再对 InSafeZone 绝对免伤！
                float d2 = (n.X - bx) * (n.X - bx) + (n.Z - bz) * (n.Z - bz);
                if (d2 <= blastR2)
                {
                    // 自建防空洞/加固掩体与自制防爆护盾工具均可提供高额免伤防护
                    float dmg = (n.CurrentAction == ActionType.FortifyShelter ? 0.22f : 0.85f) * warScale;
                    if (n.ActiveShelterBlastMitigation > 0.05f)
                        dmg *= MathF.Max(0.14f, 1f - n.ActiveShelterBlastMitigation);
                    float shield = n.ActiveBlastShield;
                    if (shield > 0.1f && n.EquippedTool != null)
                    {
                        dmg *= MathF.Max(0.25f, 1f - shield * 0.68f);
                        n.EquippedTool.Durability = MathF.Max(0f, n.EquippedTool.Durability - 0.18f);
                        n.ToolSavesCount++;
                    }
                    n.Health -= n.ScaleIncomingDamage(dmg);
                    if (n.Health <= 0f)
                    {
                        n.Health = 0f;
                        n.CurrentAction = ActionType.Dead;
                        n.CauseOfDeath = DeathCause.WarBombing;
                        n.PushMemory(simHour, n.InSafeZone ? "以为北山安全却惨遭流弹炮火覆盖遇难" : "在城区轰炸中未能及时进入掩体遇难", 1.0f);
                    }
                }
            }

            // 汽车目标大且载有易燃汽油，比行人更容易被炸毁殉爆（波及半径 1.35x）
            float vehicleBlastR2 = blastR2 * 1.82f;
            for (int vIdx = 0; vIdx < vehicles.Count; vIdx++)
            {
                var v = vehicles[vIdx];
                if (v.IsDestroyed) continue;
                float vd2 = (v.X - bx) * (v.X - bx) + (v.Z - bz) * (v.Z - bz);
                if (vd2 > vehicleBlastR2) continue;

                // 有油车辆受冲击波极易油箱殉爆，无油空车概率低很多
                float detonateProb = v.Fuel > 4f ? 0.85f : 0.25f;
                if (rng.NextDouble() < detonateProb)
                {
                    DetonateVehicleByBlast(v, grid, npcs, simHour, DeathCause.WarBombing, "所乘车辆遭炮火波及引发油箱剧烈殉爆！");
                }
            }
        }
    }

    private static void DetonateVehicleByBlast(
        VehicleAgent v,
        WorldGridState grid,
        IReadOnlyList<NPCAgent> npcs,
        float simHour,
        DeathCause cause,
        string memoryText)
    {
        v.IsDestroyed = true;
        v.IsAbandoned = true;
        v.Fuel = 0f;
        v.CurrentSpeedMps = 0f;

        int vCell = grid.ToCellIndex(v.X, v.Z);
        grid.FireIntensity[vCell] = MathF.Max(grid.FireIntensity[vCell], 0.90f);
        grid.SmokeDensity[vCell] = MathF.Min(1f, grid.SmokeDensity[vCell] + 0.65f);
        grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, v.X, v.Z, grid.CellSize * 1.15f, 0.95f));

        for (int pIdx = 0; pIdx < v.PassengerIds.Count; pIdx++)
        {
            int pid = v.PassengerIds[pIdx];
            if (pid < 0 || pid >= npcs.Count) continue;
            var p = npcs[pid];
            p.VehicleId = null;
            if (!p.IsAlive) continue;
            p.Health -= p.ScaleIncomingDamage(0.88f);
            if (p.Health <= 0f)
            {
                p.Health = 0f;
                p.CurrentAction = ActionType.Dead;
                p.CauseOfDeath = cause;
                p.PushMemory(simHour, memoryText, 1.0f);
            }
            else
            {
                p.WalkEdgeId = -1;
                p.Panic = 1.0f;
                p.PushMemory(simHour, "车辆油箱爆炸瞬间带伤跳车逃生！", 0.95f);
            }
        }
        v.PassengerIds.Clear();
    }
}
