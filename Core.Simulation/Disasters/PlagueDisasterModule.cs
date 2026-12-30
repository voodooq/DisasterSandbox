using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Traffic;

namespace Core.Simulation.Disasters;

/// <summary>
/// 随机化未知致命瘟疫模块：
/// - 零号潜伏者随机散布全城，且有概率提前混入高避险北撤人群；
/// - 灾后若北山避难营地人员过度扎堆，随机触发“营地聚集性超级传播”意外反转！
/// </summary>
public sealed class PlagueDisasterModule : IDisasterModule
{
    public string Name => "未知致命瘟疫";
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

    private bool _doctorAlerted;
    private bool _quarantineApplied;
    private float _campOutbreakTimerSec = 55f;
    private bool _campSuperSpreadTriggered;

    public void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour)
    {
        if (!_doctorAlerted && remainingHours <= 18f)
        {
            _doctorAlerted = true;
            for (int i = 0; i < npcs.Count; i++)
                if (npcs[i].Role == AgentRole.Doctor)
                    BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 0.78f, simHour);
        }
    }

    public void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour)
    {
        if (IsActive) return;
        IsActive = true;

        int detSeed = npcs.Count * 104729 + (npcs.Count > 0 ? (int)(npcs[0].HomeX * 53f) : 0);
        var rng = new Random(detSeed);

        // 随机在全图撒播 18 名零号潜伏者（含 3 名刻意混入提前撤离的市民，使任何地区都不是绝对安全！）
        int seeded = 0;
        int tries = 0;
        while (seeded < 18 && tries < npcs.Count * 2)
        {
            tries++;
            var candidate = npcs[rng.Next(npcs.Count)];
            if (!candidate.IsAlive || candidate.InfectionState != HealthInfectionState.Susceptible) continue;
            candidate.InfectionState = HealthInfectionState.Exposed;
            candidate.InfectionTimerHours = 1.2f + (float)rng.NextDouble() * 1.6f;
            seeded++;
        }

        _campOutbreakTimerSec = 45f + (float)rng.NextDouble() * 35f;
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Critical,
            "☣️ 致命瘟疫在多处街区同时出现隐匿感染者，人群密集处极易爆发传播！",
            0f, 0f));
    }

    public void OnGridTick(WorldGridState grid, float dtSec)
    {
        if (!IsActive) return;
        for (int i = 0; i < grid.PathogenDensity.Length; i++)
            grid.PathogenDensity[i] = MathF.Max(0f, grid.PathogenDensity[i] - 0.018f * dtSec);
    }

    public void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec)
    {
        if (!IsActive || _quarantineApplied) return;
        _quarantineApplied = true;
        // 随机对约 20% 城市主干道及出城口设立检疫卡口，制造随机交通瓶颈
        for (int i = 0; i < roadGraph.Edges.Count; i++)
        {
            var e = roadGraph.Edges[i];
            if (roadGraph.Nodes[e.ToNodeId].IsSafeZoneExit || (e.Type == RoadType.Arterial && (i % 5 == 0)))
                e.Blockage = MathF.Min(0.80f, e.Blockage + 0.52f);
        }
    }

    public void OnEntityTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float dtSec, float simHour, Random rng)
    {
        if (!IsActive) return;
        float dtHours = dtSec / 15f;

        // 局中黑天鹅反转：避难营地人群过度拥挤时突发潜伏者超级传播！
        if (!_campSuperSpreadTriggered)
        {
            _campOutbreakTimerSec -= dtSec;
            if (_campOutbreakTimerSec <= 0f)
            {
                int safeCount = 0;
                NPCAgent? campSample = null;
                for (int i = 0; i < npcs.Count; i++)
                {
                    if (npcs[i].IsAlive && npcs[i].InSafeZone)
                    {
                        safeCount++;
                        campSample ??= npcs[i];
                    }
                }

                if (safeCount >= 25 && campSample != null)
                {
                    _campSuperSpreadTriggered = true;
                    int infectedInCamp = 0;
                    for (int i = 0; i < npcs.Count && infectedInCamp < 8; i++)
                    {
                        var n = npcs[i];
                        if (!n.IsAlive || !n.InSafeZone || n.InfectionState != HealthInfectionState.Susceptible) continue;
                        if (rng.NextDouble() < 0.25)
                        {
                            n.InfectionState = HealthInfectionState.Infected;
                            n.InfectionTimerHours = 5.5f;
                            int idx = grid.ToCellIndex(n.X, n.Z);
                            grid.PathogenDensity[idx] = MathF.Min(1f, grid.PathogenDensity[idx] + 0.75f);
                            infectedInCamp++;
                        }
                    }

                    grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                        NewsAlertSeverity.Critical,
                        "⚠️ 意外反转：北山避难营地发现隐匿超级传播者，扎堆避险点突发聚集性疫情！",
                        campSample.X, campSample.Z));
                }
                else
                {
                    _campOutbreakTimerSec = 25f;
                }
            }
        }

        float pScale = Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * _intensityBoostMultiplier;
        // 1. 感染者向脚下网格释放病原体（营地一旦爆发，密集区同样具备高气溶胶浓度）
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive) continue;
            if (n.InfectionState is HealthInfectionState.Exposed or HealthInfectionState.Infected)
            {
                int idx = grid.ToCellIndex(n.X, n.Z);
                float baseEmit = (n.InfectionState == HealthInfectionState.Infected ? 0.14f : 0.06f) * pScale;
                float safeMul = _campSuperSpreadTriggered ? 0.85f : 0.35f;
                float emit = n.InSafeZone ? baseEmit * safeMul : baseEmit;
                grid.PathogenDensity[idx] = MathF.Min(1f, grid.PathogenDensity[idx] + emit * dtSec);
            }
        }

        // 2. SEIR 状态演进与易感人群感染判定
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive || n.HasEscapedRegion) continue;

            if (n.InfectionState == HealthInfectionState.Susceptible)
            {
                int idx = grid.ToCellIndex(n.X, n.Z);
                float pDensity = grid.PathogenDensity[idx];
                float medShield = MathF.Max(n.ActiveMedicalProtection, n.ActiveShelterBioMitigation);
                if (pDensity > 0.10f && rng.NextDouble() < pDensity * (1f - medShield * 0.80f) * 0.017f * pScale * n.InfectionSusceptibility * dtSec)
                {
                    n.InfectionState = HealthInfectionState.Exposed;
                    n.InfectionTimerHours = 2.2f;
                }
            }
            else if (n.InfectionState == HealthInfectionState.Exposed)
            {
                n.InfectionTimerHours -= dtHours;
                if (n.InfectionTimerHours <= 0f)
                {
                    n.InfectionState = HealthInfectionState.Infected;
                    n.InfectionTimerHours = 6f;
                    n.PushMemory(simHour, "出现高热症状，疑似感染未知瘟疫", 0.9f);
                }
            }
            else if (n.InfectionState == HealthInfectionState.Infected)
            {
                float medShield = MathF.Max(n.ActiveMedicalProtection, n.ActiveShelterBioMitigation * 0.85f);
                n.Health -= n.ScaleIncomingDamage(0.018f * pScale * (1f - medShield * 0.58f) * dtSec);
                n.InfectionTimerHours -= dtHours;
                if (n.Health <= 0f)
                {
                    n.Health = 0f;
                    n.CurrentAction = ActionType.Dead;
                    n.CauseOfDeath = DeathCause.Plague;
                    n.PushMemory(simHour, "因重症感染且缺医少药遇难", 1f);
                }
                else if (n.InfectionTimerHours <= 0f)
                {
                    n.InfectionState = HealthInfectionState.Recovered;
                    n.PushMemory(simHour, "熬过病程康复并获得免疫", 0.8f);
                }
            }
        }
    }
}
