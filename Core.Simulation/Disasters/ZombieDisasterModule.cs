using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Traffic;

namespace Core.Simulation.Disasters;

/// <summary>
/// 随机化僵尸潮爆发模块：
/// - 首批零号僵尸随机在全城 3 个随机地点同时异变爆发；
/// - 灾后随机触发“避难营地内部潜伏咬伤者突然尸变”，打破安全区高枕无忧！
/// </summary>
public sealed class ZombieDisasterModule : IDisasterModule
{
    public string Name => "僵尸潮爆发";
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

    private bool _sentPoliceAlert;
    private bool _sentViralRumor;
    private float _campMutinyTimerSec = 50f;
    private bool _campMutinyTriggered;

    public void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour)
    {
        if (!_sentPoliceAlert && remainingHours <= 18f)
        {
            _sentPoliceAlert = true;
            for (int i = 0; i < npcs.Count; i++)
                if (npcs[i].Role is AgentRole.Police or AgentRole.Doctor)
                    BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 0.72f, simHour);
        }

        if (!_sentViralRumor && remainingHours <= 6f)
        {
            _sentViralRumor = true;
            for (int i = 0; i < npcs.Count; i++)
            {
                if (npcs[i].Traits.Skepticism < 0.55f)
                    BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.SocialChat, 0.60f, simHour, 0.35f);
            }
        }
    }

    public void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour)
    {
        if (IsActive) return;
        IsActive = true;

        int detSeed = npcs.Count * 3571 + (npcs.Count > 0 ? (int)(npcs[0].HomeZ * 173f) : 0);
        var rng = new Random(detSeed);

        // 随机选取 3 个爆发中心，每个中心转化周边 8 名零号僵尸（全图随机爆发而非固定市中心）
        int turned = 0;
        for (int c = 0; c < 3 && turned < 24; c++)
        {
            float ox = (float)(rng.NextDouble() * 2 - 1) * grid.MapSize * 0.36f;
            float oz = (float)(rng.NextDouble() * 1.4 - 0.5) * grid.MapSize * 0.38f;
            int localTurned = 0;

            for (int i = 0; i < npcs.Count && localTurned < 8 && turned < 24; i++)
            {
                var n = npcs[i];
                if (!n.IsAlive) continue;
                float d2 = (n.X - ox) * (n.X - ox) + (n.Z - oz) * (n.Z - oz);
                if (d2 < 110f * 110f)
                {
                    TurnIntoZombie(n, simHour);
                    localTurned++;
                    turned++;
                }
            }
        }

        // 若某中心人太少未满 24 只，随机补齐
        int tries = 0;
        while (turned < 24 && tries < npcs.Count)
        {
            tries++;
            var n = npcs[rng.Next(npcs.Count)];
            if (!n.IsAlive) continue;
            TurnIntoZombie(n, simHour);
            turned++;
        }

        _campMutinyTimerSec = 42f + (float)rng.NextDouble() * 35f;
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Critical,
            "🧟 丧尸围城爆发：多个街区同时出现异变感染者，尸群正循声扑向喧闹区！",
            0f, 0f));
    }

    public void OnGridTick(WorldGridState grid, float dtSec)
    {
        if (!IsActive) return;
        for (int i = 0; i < grid.NoiseDensity.Length; i++)
            grid.NoiseDensity[i] = MathF.Max(0f, grid.NoiseDensity[i] - 0.18f * dtSec);
    }

    public void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec)
    {
        if (!IsActive) return;
        for (int i = 0; i < roadGraph.Edges.Count; i++)
        {
            var e = roadGraph.Edges[i];
            if (e.CongestionRatio > 0.75f)
            {
                var na = roadGraph.Nodes[e.FromNodeId];
                var nb = roadGraph.Nodes[e.ToNodeId];
                int idx = grid.ToCellIndex((na.X + nb.X) * 0.5f, (na.Z + nb.Z) * 0.5f);
                grid.NoiseDensity[idx] = MathF.Min(1f, grid.NoiseDensity[idx] + 0.45f * dtSec);
            }
        }
    }

    public void OnEntityTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float dtSec, float simHour, Random rng)
    {
        if (!IsActive) return;
        float dtHours = dtSec / 15f;
        int r = grid.Resolution;
        float half = grid.MapSize * 0.5f;

        // 局中黑天鹅反转：逃进北山营地的人群中突发隐瞒伤情者异变，安全区内部瞬间炸开二次尸潮！
        if (!_campMutinyTriggered)
        {
            _campMutinyTimerSec -= dtSec;
            if (_campMutinyTimerSec <= 0f)
            {
                int turnedInCamp = 0;
                float alertX = 0f, alertZ = -half * 0.72f;
                for (int i = 0; i < npcs.Count && turnedInCamp < 4; i++)
                {
                    var n = npcs[i];
                    if (!n.IsAlive || !n.InSafeZone) continue;
                    if (rng.NextDouble() < 0.18)
                    {
                        TurnIntoZombie(n, simHour);
                        alertX = n.X;
                        alertZ = n.Z;
                        turnedInCamp++;
                    }
                }

                if (turnedInCamp > 0)
                {
                    _campMutinyTriggered = true;
                    grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                        NewsAlertSeverity.Critical,
                        $"⚠️ 意外反转：北山避难营地内部有隐瞒咬伤者突发变异（{turnedInCamp}人尸变），避难所防线崩溃！",
                        alertX, alertZ));
                }
                else
                {
                    _campMutinyTimerSec = 25f;
                }
            }
        }

        // 1. 活人奔跑、抢劫、恐慌尖叫注入噪音场；被咬伤者推进转化倒计时
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (n.IsZombie || !n.IsAlive) continue;

            if (n.CurrentAction is ActionType.FleeDanger or ActionType.LootSupplies || n.Panic > 0.65f)
            {
                int idx = grid.ToCellIndex(n.X, n.Z);
                grid.NoiseDensity[idx] = MathF.Min(1f, grid.NoiseDensity[idx] + 0.25f * dtSec);
            }

            if (n.IsBitten)
            {
                n.ZombieTurnTimerHours -= dtHours;
                if (n.ZombieTurnTimerHours <= 0f)
                    TurnIntoZombie(n, simHour);
            }
        }

        // 2. 僵尸沿 NoiseDensity 梯度追击并撕咬近身活人
        for (int i = 0; i < npcs.Count; i++)
        {
            var z = npcs[i];
            if (!z.IsZombie) continue;

            int cIdx = grid.ToCellIndex(z.X, z.Z);
            int gx = cIdx % r;
            int gz = cIdx / r;
            float bestNoise = grid.NoiseDensity[cIdx];
            float dirX = (float)(rng.NextDouble() * 2 - 1);
            float dirZ = (float)(rng.NextDouble() * 2 - 1);

            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    int nx = gx + dx, nz = gz + dz;
                    if (nx < 0 || nx >= r || nz < 0 || nz >= r) continue;
                    float noise = grid.NoiseDensity[nz * r + nx];
                    if (noise > bestNoise)
                    {
                        bestNoise = noise;
                        dirX = dx;
                        dirZ = dz;
                    }
                }
            }

            float len = MathF.Sqrt(dirX * dirX + dirZ * dirZ);
            if (len > 0.01f)
            {
                float ux = dirX / len;
                float uz = dirZ / len;
                float zombieSpeedMps = 3.55f * (0.60f + 0.40f * Math.Clamp(HazardIntensityScale, 0.45f, 1.0f)) * (0.85f + 0.15f * _intensityBoostMultiplier);
                z.X = Math.Clamp(z.X + ux * zombieSpeedMps * dtSec, -half, half);
                z.Z = Math.Clamp(z.Z + uz * zombieSpeedMps * dtSec, -half, half);
                z.HeadingX = ux;
                z.HeadingZ = uz;
            }

            for (int j = 0; j < npcs.Count; j++)
            {
                var victim = npcs[j];
                if (!victim.IsAlive || victim.IsBitten || victim.HasEscapedRegion) continue;
                float d2 = (victim.X - z.X) * (victim.X - z.X) + (victim.Z - z.Z) * (victim.Z - z.Z);
                if (d2 > 30.25f) continue;

                BeliefPropagator.ApplyMessage(victim, InfoSourceType.DirectWitness, 1.0f, simHour);
                victim.Panic = Math.Clamp(victim.Panic + 0.45f, 0f, 1f);

                float baseBiteChance = victim.CurrentAction == ActionType.FortifyShelter ? 0.06f : 0.28f;
                // 自建防火防尸堡垒/防空洞大幅阻挡僵尸扑咬 + 力量强壮者更易徒手挣脱
                float shelterBlock = 1f - victim.ActiveShelterZombieMitigation * 0.85f;
                float biteChance = (baseBiteChance * shelterBlock * Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * _intensityBoostMultiplier) / MathF.Max(0.60f, victim.PhysicalStrength);
                if (rng.NextDouble() < biteChance * dtSec)
                {
                    victim.IsBitten = true;
                    victim.ZombieTurnTimerHours = 0.4f + (float)rng.NextDouble() * 0.6f;
                    victim.PushMemory(simHour, "在逃生途中遭到僵尸咬伤，开始出现异变", 1.0f);
                }
            }
        }
    }

    private static void TurnIntoZombie(NPCAgent npc, float simHour)
    {
        npc.IsZombie = true;
        npc.IsBitten = false;
        npc.Health = 0f;
        npc.VehicleId = null;
        npc.CurrentAction = ActionType.Dead;
        npc.CauseOfDeath = DeathCause.ZombieBite;
        npc.PushMemory(simHour, "彻底转化为僵尸并加入尸潮", 1.0f);
    }
}
