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

        if (!_windInitialized)
        {
            float angle = (float)(rng.NextDouble() * Math.PI * 2);
            _windX = MathF.Cos(angle);
            _windZ = MathF.Sin(angle);
            _windInitialized = true;
        }

        int r = grid.Resolution;
        int originCount = rng.NextDouble() < 0.45 ? 2 : 1;
        string[] compass = { "城东", "城西", "城南", "城北麓", "中心商圈" };
        string originLabel = string.Empty;

        for (int o = 0; o < originCount; o++)
        {
            int dir = rng.Next(0, 5);
            (int cx, int cz) = dir switch
            {
                0 => (r - 3, rng.Next(r / 3, r - 4)),
                1 => (2, rng.Next(r / 3, r - 4)),
                2 => (rng.Next(4, r - 4), r - 3),
                3 => (rng.Next(4, r - 4), Math.Max(2, r / 4)),
                _ => (r / 2 + rng.Next(-3, 4), r / 2 + rng.Next(-2, 4))
            };
            IgniteCluster(grid, cx, cz, radiusCells: 2);
            originLabel = string.IsNullOrEmpty(originLabel) ? compass[dir] : $"{originLabel}与{compass[dir]}";
        }

        _windShiftCooldownSec = 38f + (float)rng.NextDouble() * 30f;
        var (wx0, wz0) = grid.CellToWorldCenter((r / 2) * r + r / 2);
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Critical,
            $"🔥 突发特大火灾：{originLabel}燃起烈火，大风正加速火势蔓延！",
            wx0, wz0));
    }

    private static void IgniteCluster(WorldGridState grid, int cx, int cz, int radiusCells)
    {
        int r = grid.Resolution;
        for (int dz = -radiusCells; dz <= radiusCells; dz++)
        {
            for (int dx = -radiusCells; dx <= radiusCells; dx++)
            {
                int gx = Math.Clamp(cx + dx, 0, r - 1);
                int gz = Math.Clamp(cz + dz, 0, r - 1);
                grid.FireIntensity[gz * r + gx] = MathF.Max(grid.FireIntensity[gz * r + gx], 0.92f);
                grid.Fuel[gz * r + gx] = MathF.Max(grid.Fuel[gz * r + gx], 0.55f);
            }
        }
    }

    public void OnGridTick(WorldGridState grid, float dtSec)
    {
        if (!IsActive) return;
        int r = grid.Resolution;
        var nextFire = (float[])grid.FireIntensity.Clone();
        var nextSmoke = (float[])grid.SmokeDensity.Clone();

        for (int gz = 0; gz < r; gz++)
        {
            for (int gx = 0; gx < r; gx++)
            {
                int idx = gz * r + gx;
                float f = grid.FireIntensity[idx];
                if (f > 0.05f)
                {
                    grid.Fuel[idx] = MathF.Max(0f, grid.Fuel[idx] - 0.0085f * dtSec);
                    nextFire[idx] = grid.Fuel[idx] <= 0.01f
                        ? MathF.Max(0f, f - 0.032f * dtSec)
                        : MathF.Min(1f, f + 0.020f * dtSec);
                    nextSmoke[idx] = MathF.Min(1f, nextSmoke[idx] + f * 0.075f * dtSec);

                    if (f < 0.78f && nextFire[idx] >= 0.78f && grid.PendingVfxEvents.Count < 8 && ((idx * 31 + (int)(f * 100)) % 5 == 0))
                    {
                        var (wx, wz) = grid.CellToWorldCenter(idx);
                        grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, wx, wz, grid.CellSize * 0.95f, 0.72f));
                    }

                    for (int dz = -1; dz <= 1; dz++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dz == 0) continue;
                            int nx = gx + dx, nz = gz + dz;
                            if (nx < 0 || nx >= r || nz < 0 || nz >= r) continue;
                            int nIdx = nz * r + nx;
                            if (grid.Fuel[nIdx] <= 0.04f) continue;

                            float len = MathF.Sqrt(dx * dx + dz * dz);
                            float dot = (dx / len) * _windX + (dz / len) * _windZ;
                            // 顺风强势扩散，逆风明显受阻，避免全图无差别焦土化
                            float windBoost = dot > 0f ? (1f + dot * 1.25f) : MathF.Max(0.10f, 0.35f + dot * 0.30f);
                            float spread = f * grid.Fuel[nIdx] * windBoost * 0.014f * dtSec;
                            nextFire[nIdx] = MathF.Min(1f, nextFire[nIdx] + spread);
                        }
                    }
                }
                else
                {
                    nextSmoke[idx] = MathF.Max(0f, nextSmoke[idx] - 0.012f * dtSec);
                }
            }
        }

        Array.Copy(nextFire, grid.FireIntensity, nextFire.Length);
        Array.Copy(nextSmoke, grid.SmokeDensity, nextSmoke.Length);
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

        // 局中黑天鹅反转：随机风向剧变 + 飞火跨区引燃原本安全的避难营地或郊区树林！
        _windShiftCooldownSec -= dtSec;
        if (_windShiftCooldownSec <= 0f && _spotFireCount < 2)
        {
            _spotFireCount++;
            _windShiftCooldownSec = 70f + (float)rng.NextDouble() * 55f;

            // 风向大角度突变（65° ~ 150°）
            float curAng = MathF.Atan2(_windZ, _windX);
            float deltaAng = (rng.NextDouble() < 0.5 ? 1f : -1f) * (1.15f + (float)rng.NextDouble() * 1.45f);
            _windX = MathF.Cos(curAng + deltaAng);
            _windZ = MathF.Sin(curAng + deltaAng);

            // 60% 概率飞火直接扑向已进入北山避难高地的人群聚集处，打破绝对安全幻想！
            NPCAgent? targetAnchor = null;
            if (rng.NextDouble() < 0.60)
            {
                for (int i = 0; i < npcs.Count; i++)
                {
                    if (npcs[i].IsAlive && npcs[i].InSafeZone)
                    {
                        targetAnchor = npcs[i];
                        if (rng.NextDouble() < 0.25) break;
                    }
                }
            }

            float sx = targetAnchor != null ? targetAnchor.X : (float)(rng.NextDouble() * 2 - 1) * grid.MapSize * 0.35f;
            float sz = targetAnchor != null ? targetAnchor.Z : -grid.MapSize * 0.36f;
            int cIdx = grid.ToCellIndex(sx, sz);
            grid.FireIntensity[cIdx] = MathF.Max(grid.FireIntensity[cIdx], 0.88f);
            grid.Fuel[cIdx] = MathF.Max(grid.Fuel[cIdx], 0.38f);

            grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, sx, sz, grid.CellSize * 1.1f, 0.85f));
            string area = targetAnchor != null ? "北山避难林区" : "郊外安全隔离带";
            grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Critical,
                $"⚠️ 意外反转：大风突转向！飞火跨越防线直接引燃{area}，避难者被迫紧急转移！",
                sx, sz));
        }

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
                npc.Health -= npc.ScaleIncomingDamage((f * 0.036f + s * 0.010f) * shelterMul * dtSec);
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
