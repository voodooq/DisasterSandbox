using System.Text;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Crises;
using Core.Simulation.Traffic;
using Core.Simulation.World;

namespace Core.Simulation.Analytics;

/// <summary>
/// 终局 KOL 势力结算条目
/// </summary>
public readonly record struct KolFactionSummary(
    int KolId,
    string Name,
    string Occupation,
    KolIdeology Ideology,
    string DoctrineTitle,
    bool IsPlayerAppointed,
    bool IsAlive,
    int SurvivingFollowers,
    float RemainingSupplies,
    int SabotageCount,
    int BetrayedCount,
    int? AlliedKolId,
    string? AlliedKolName);

/// <summary>
/// 终局幸存者（或代表性遇难者）名录档案
/// </summary>
public readonly record struct SurvivorProfile(
    int Id,
    string Name,
    AgentRole Role,
    string Occupation,
    NpcGender Gender,
    int Age,
    BodyBuild Build,
    bool IsKol,
    KolIdeology Ideology,
    string FactionLabel,
    string EquippedToolName,
    float Health,
    float SuppliesDays,
    bool InSafeZone,
    bool HasEscapedRegion,
    string EscapedDirectionLabel,
    bool InBuiltShelter,
    DeathCause CauseOfDeath,
    string LastMemory)
{
    public string DemographicShortTag =>
        $"{(Gender == NpcGender.Female ? "女" : "男")}·{Age}岁·{(Build switch { BodyBuild.Slim => "纤瘦", BodyBuild.Athletic => "健壮", BodyBuild.Stocky => "敦实", _ => "匀称" })}";
}

public sealed class SurvivalReport
{
    public int Seed { get; init; }
    public SimulationEndState EndState { get; init; }
    public string DisasterSummary { get; init; } = string.Empty;
    public float ElapsedSimHours { get; init; }
    public int TotalPopulation { get; init; }
    public int Survivors { get; init; }
    public float SurvivalRatePercent => TotalPopulation > 0 ? (Survivors * 100f / TotalPopulation) : 0f;
    public int SafeZoneSurvivors { get; init; }
    public int EscapedRegionSurvivors { get; init; }
    public int BuiltSheltersCount { get; init; }
    public int ShelteredSurvivors { get; init; }
    public List<string> NotableShelters { get; init; } = new();
    public Dictionary<DeathCause, int> DeathsByCause { get; init; } = new();
    /// <summary>
    /// 动态随机/AI原创灾难的细分死因统计（如“极寒暴风雪冻毙”: 12，“近地陨石撞击”: 5）
    /// </summary>
    public Dictionary<string, int> DynamicDeathsByLabel { get; init; } = new();
    public Dictionary<string, (int Survivors, int Total)> TraitGroupSurvival { get; init; } = new();
    public float PeakRoadDeadlockPercent { get; init; }
    public int AbandonedVehicles { get; init; }
    public double AvgTickMilliseconds { get; init; }

    public int TotalAlliances { get; init; }
    public int TotalSabotages { get; init; }
    public int TotalStarvationDefections { get; init; }
    public int TotalToolsCrafted { get; init; }
    public int TotalToolSaves { get; init; }
    public int TotalMutualAidSaves { get; init; }
    // 线上/本地认知公平性统计指标
    public int TotalAiDecisions { get; init; }
    public float AvgDecisionsPerAgent => TotalPopulation > 0 ? (TotalAiDecisions / (float)TotalPopulation) : 0f;
    public int PreDisasterThoughtBudget { get; init; }
    public int PreDisasterThoughtsCompleted { get; init; }
    public int CrisisEvalCalls { get; init; }
    public int CrisisEvalSkipped { get; init; }
    public List<CraftedTool> NotableInventions { get; init; } = new();
    public List<KolFactionSummary> TopFactions { get; init; } = new();
    public List<SurvivorProfile> SurvivorProfiles { get; init; } = new();
    public List<SurvivorProfile> FinalCasualties { get; init; } = new();

    // 本局隐藏灾前化解危机终局揭晓字段（局中保密，终局一次性揭晓真相）
    public string CrisisPlanTitle { get; init; } = string.Empty;
    public int CrisisSolvedSteps { get; init; }
    public int CrisisTotalSteps { get; init; }
    public List<string> CrisisSecretRevealLines { get; init; } = new();
    /// <summary>
    /// 第二期「暗流」隐藏破坏者终局真相揭晓行（默认空，仅在开启暗流或存在指控/内奸时填充）
    /// </summary>
    public List<string> SaboteurRevealLines { get; init; } = new();

    public static string GetDeathCauseLabel(DeathCause cause) => cause switch
    {
        DeathCause.Fire           => "大火焚烧/飞火",
        DeathCause.Plague         => "致命瘟疫",
        DeathCause.ChaosTrample   => "恐慌踩踏",
        DeathCause.ZombieBite     => "丧尸围城/尸变",
        DeathCause.AlienStrike    => "外星轨道洗地",
        DeathCause.WarBombing     => "战争轰炸/流弹",
        DeathCause.Starvation        => "断粮饿死",
        DeathCause.DynamicAnomaly    => "动态异变灾害",
        DeathCause.UntreatedBleeding => "失血过多未获救治",
        DeathCause.DelayedRescue     => "受困失救遇难",
        _                            => "其他"
    };

    public static string GetAgentDeathCauseLabel(NPCAgent agent) =>
        agent.CauseOfDeath == DeathCause.DynamicAnomaly && !string.IsNullOrWhiteSpace(agent.CustomDeathCauseLabel)
            ? agent.CustomDeathCauseLabel
            : GetDeathCauseLabel(agent.CauseOfDeath);

    public string FormatConsoleSummary()
    {
        string verdict = EndState switch
        {
            SimulationEndState.DisasterAvertedVictory => "【终局：🌟 全城齐心协力 — 成功在灾难失控前化解危机！】",
            SimulationEndState.DisasterVictory        => "【终局：灾难一方获胜 — 人类社会全员覆灭】",
            SimulationEndState.SurvivorsVictory       => "【终局：人类文明幸存 — 熬过灾难考验】",
            _                                         => "【阶段快照（尚未终局）】"
        };

        var sb = new StringBuilder();
        sb.AppendLine("================ 灾后社会存活复盘报告 ================");
        sb.AppendLine(verdict);
        sb.AppendLine($"灾难组合: {DisasterSummary} | 世界种子: #{Seed} | 历时: {ElapsedSimHours:F1}h");
        sb.AppendLine($"总人口: {TotalPopulation} | 存活: {Survivors} ({SurvivalRatePercent:F1}%) | 安全区存活: {SafeZoneSurvivors}");
        sb.AppendLine($"性能压测: 平均单步模拟耗时 {AvgTickMilliseconds:F3} ms");
        sb.AppendLine($"道路压力: 峰值死锁路段占比 {PeakRoadDeadlockPercent:F1}% | 全城弃车数: {AbandonedVehicles} 辆");
        sb.AppendLine($"阵营博弈: 结盟 {TotalAlliances} 次 | 互相陷害 {TotalSabotages} 次 | 断粮叛逃 {TotalStarvationDefections} 人次 | 自发发明工具 {TotalToolsCrafted} 件(抗灾生效 {TotalToolSaves} 次)");
        if (TotalAiDecisions > 0 || PreDisasterThoughtBudget > 0)
        {
            string budgetTag = PreDisasterThoughtBudget > 0 ? $" | 灾前思考配额 {PreDisasterThoughtsCompleted}/{PreDisasterThoughtBudget}" : string.Empty;
            sb.AppendLine($"认知公平: 总AI决策 {TotalAiDecisions} 次(人均 {AvgDecisionsPerAgent:F1} 次){budgetTag} | 裁判调用 {CrisisEvalCalls} 次(拦截盲试 {CrisisEvalSkipped} 次)");
        }

        if (TopFactions.Count > 0)
        {
            sb.AppendLine("--- 最终 KOL 势力排行 ---");
            for (int i = 0; i < Math.Min(5, TopFactions.Count); i++)
            {
                var f = TopFactions[i];
                string crown = i == 0 && (f.IsAlive || f.SurvivingFollowers > 0) ? "🏆胜出" : $"#{i + 1}";
                string aliveTag = f.IsAlive ? "领袖存活" : "领袖已故";
                string allyTag = !string.IsNullOrEmpty(f.AlliedKolName) ? $" | 盟友:{f.AlliedKolName}" : "";
                sb.AppendLine($"  {crown} {f.Name}({f.Occupation}) [{f.DoctrineTitle}] ({aliveTag}) | 存活信徒:{f.SurvivingFollowers} | 余粮:{f.RemainingSupplies:F0} | 陷害:{f.SabotageCount}{allyTag}");
            }
        }

        sb.AppendLine("--- 死因归因 ---");
        foreach (var kv in DeathsByCause)
            if (kv.Key != DeathCause.None && kv.Value > 0)
                sb.AppendLine($"  {GetDeathCauseLabel(kv.Key)} ({kv.Key}): {kv.Value} 人");

        sb.AppendLine("--- 性格象限存活率对比 ---");
        foreach (var kv in TraitGroupSurvival)
        {
            float pct = kv.Value.Total > 0 ? kv.Value.Survivors * 100f / kv.Value.Total : 0f;
            sb.AppendLine($"  {kv.Key,-18}: {pct,5:F1}% ({kv.Value.Survivors}/{kv.Value.Total})");
        }
        sb.AppendLine("======================================================");
        return sb.ToString();
    }
}

public static class SurvivalReportGenerator
{
    public static SurvivalReport Build(
        int seed,
        IReadOnlyList<NPCAgent> npcs,
        RoadGraph roadGraph,
        double avgTickMs)
    {
        return Build(seed, SimulationEndState.Running, "未知灾难", 0f, npcs, roadGraph, kols: null, avgTickMs);
    }

    public static SurvivalReport Build(
        int seed,
        SimulationEndState endState,
        string disasterSummary,
        float elapsedSimHours,
        IReadOnlyList<NPCAgent> npcs,
        RoadGraph roadGraph,
        KolSystem? kols,
        double avgTickMs,
        CrisisSolutionPlan? crisisPlan = null,
        IReadOnlyList<BuiltShelter>? builtShelters = null,
        int totalAiDecisions = 0,
        int preDisasterThoughtBudget = 0,
        int preDisasterThoughtsCompleted = 0,
        int crisisEvalCalls = 0,
        int crisisEvalSkipped = 0,
        List<string>? saboteurRevealLines = null)
    {
        int survivors = 0, safeZone = 0, escapedRegion = 0, shelteredAlive = 0;
        var deaths = new Dictionary<DeathCause, int>();
        var dynamicDeaths = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (DeathCause c in Enum.GetValues<DeathCause>()) deaths[c] = 0;

        // 统计每个 KOL 的存活信徒数
        var survivingFollowersByKol = new Dictionary<int, int>();
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (n.IsAlive)
            {
                survivors++;
                if (n.InSafeZone) safeZone++;
                if (n.HasEscapedRegion) escapedRegion++;
                if (n.ShelteredInId.HasValue) shelteredAlive++;
                if (!n.IsKol && n.FollowingKolId is int kid)
                {
                    survivingFollowersByKol.TryGetValue(kid, out int cur);
                    survivingFollowersByKol[kid] = cur + 1;
                }
            }
            else
            {
                deaths[n.CauseOfDeath]++;
                if (n.CauseOfDeath == DeathCause.DynamicAnomaly)
                {
                    string lbl = string.IsNullOrWhiteSpace(n.CustomDeathCauseLabel) ? "动态异变灾害" : n.CustomDeathCauseLabel;
                    dynamicDeaths.TryGetValue(lbl, out int dc);
                    dynamicDeaths[lbl] = dc + 1;
                }
            }
        }

        // 汇总 KOL 势力最终战绩（按存活势力和总存活成员降序）
        var factions = new List<KolFactionSummary>();
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsKol) continue;
            survivingFollowersByKol.TryGetValue(n.Id, out int liveFollowers);
            string? allyName = n.AlliedKolId is int aid && aid >= 0 && aid < npcs.Count ? npcs[aid].Name : null;
            factions.Add(new KolFactionSummary(
                n.Id,
                n.Name,
                n.Occupation,
                n.Ideology,
                KolSystem.GetKolDoctrineTitle(n),
                n.IsPlayerAppointedKol,
                n.IsAlive,
                liveFollowers,
                n.FactionSupplies,
                n.SabotageCount,
                n.BetrayedCount,
                n.AlliedKolId,
                allyName));
        }

        factions.Sort(static (a, b) =>
        {
            int scoreA = (a.IsAlive ? 1000 : 0) + a.SurvivingFollowers * 10 + (int)a.RemainingSupplies;
            int scoreB = (b.IsAlive ? 1000 : 0) + b.SurvivingFollowers * 10 + (int)b.RemainingSupplies;
            int cmp = scoreB.CompareTo(scoreA);
            return cmp != 0 ? cmp : a.KolId.CompareTo(b.KolId);
        });

        // 构建幸存者名录（KOL 优先 -> 安全区优先 -> 健康与余粮排序）
        var survivorProfiles = new List<SurvivorProfile>(survivors);
        var casualtyProfiles = new List<SurvivorProfile>(24);
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            string factionLabel;
            KolIdeology ideology = KolIdeology.None;
            if (n.IsKol)
            {
                ideology = n.Ideology;
                factionLabel = $"👑领袖·{KolSystem.GetKolDoctrineTitle(n)}";
            }
            else if (n.FollowingKolId is int kid && kid >= 0 && kid < npcs.Count)
            {
                ideology = npcs[kid].Ideology;
                factionLabel = $"{npcs[kid].Name}({KolSystem.GetKolDoctrineTitle(npcs[kid])})";
            }
            else
            {
                factionLabel = "独立幸存者";
            }

            string lastMem = n.Memories.Count > 0 ? n.Memories[0].Summary : "历经灾难挣扎求生";
            var profile = new SurvivorProfile(
                n.Id, n.Name, n.Role, n.Occupation, n.Gender, n.Age, n.Build, n.IsKol, ideology, factionLabel,
                n.EquippedTool?.Name ?? string.Empty,
                n.Health, n.SuppliesDays, n.InSafeZone, n.HasEscapedRegion, n.EscapedDirectionLabel, n.ShelteredInId.HasValue, n.CauseOfDeath, lastMem);

            if (n.IsAlive)
                survivorProfiles.Add(profile);
            else if (casualtyProfiles.Count < 24 && (n.IsKol || n.Role != AgentRole.Civilian || n.Memories.Count > 1))
                casualtyProfiles.Add(profile);
        }

        survivorProfiles.Sort(static (a, b) =>
        {
            int k = b.IsKol.CompareTo(a.IsKol);
            if (k != 0) return k;
            int s = b.InSafeZone.CompareTo(a.InSafeZone);
            if (s != 0) return s;
            int h = b.Health.CompareTo(a.Health);
            return h != 0 ? h : b.SuppliesDays.CompareTo(a.SuppliesDays);
        });

        var traitGroups = new Dictionary<string, (int, int)>
        {
            ["单打独斗(独立求生者)"] = CountGroup(npcs, n => !n.IsKol && n.FollowingKolId == null),
            ["派系抱团(KOL与追随者)"] = CountGroup(npcs, n => n.IsKol || n.FollowingKolId != null),
            ["少年群体(12-17岁)"]     = CountGroup(npcs, n => n.AgeGroup == AgeGroup.Youth),
            ["青年群体(18-34岁)"]     = CountGroup(npcs, n => n.AgeGroup == AgeGroup.YoungAdult),
            ["中年群体(35-54岁)"]     = CountGroup(npcs, n => n.AgeGroup == AgeGroup.MiddleAged),
            ["长者群体(55岁及以上)"]  = CountGroup(npcs, n => n.AgeGroup == AgeGroup.Senior),
            ["高风险厌恶(提前撤离)"]  = CountGroup(npcs, n => n.Traits.RiskAversion > 0.65f),
            ["高怀疑论者(观望不信)"]  = CountGroup(npcs, n => n.Traits.Skepticism > 0.65f),
            ["高利他性格(互助协作)"]  = CountGroup(npcs, n => n.Traits.Altruism > 0.65f),
            ["极度利己派(囤积掠夺)"]  = CountGroup(npcs, n => n.Traits.Altruism < 0.30f)
        };

        var notableShelters = new List<string>(8);
        if (builtShelters != null)
        {
            for (int i = 0; i < Math.Min(8, builtShelters.Count); i++)
            {
                var sh = builtShelters[i];
                string st = sh.IsOperational ? $"完好{sh.Integrity * 100:F0}%" : "已坍塌";
                notableShelters.Add($"【{sh.Name}】({sh.GetKindLabel()}·{sh.BuilderName}建·峰值{sh.PeakOccupants}人·余粮{sh.StoredFoodDays:F1}天·{st})");
            }
        }

        return new SurvivalReport
        {
            Seed = seed,
            EndState = endState,
            DisasterSummary = disasterSummary,
            ElapsedSimHours = elapsedSimHours,
            TotalPopulation = npcs.Count,
            Survivors = survivors,
            SafeZoneSurvivors = safeZone,
            EscapedRegionSurvivors = escapedRegion,
            BuiltSheltersCount = builtShelters?.Count ?? 0,
            ShelteredSurvivors = shelteredAlive,
            NotableShelters = notableShelters,
            DeathsByCause = deaths,
            DynamicDeathsByLabel = dynamicDeaths,
            TraitGroupSurvival = traitGroups,
            PeakRoadDeadlockPercent = roadGraph.PeakDeadlockShare * 100f,
            AbandonedVehicles = roadGraph.TotalAbandonedVehicles,
            AvgTickMilliseconds = avgTickMs,
            TotalAlliances = kols?.TotalAlliancesFormed ?? 0,
            TotalSabotages = kols?.TotalSabotagesExecuted ?? 0,
            TotalStarvationDefections = kols?.TotalStarvationDefections ?? 0,
            TotalToolsCrafted = kols?.TotalToolsCrafted ?? 0,
            TotalToolSaves = kols?.TotalToolSaves ?? 0,
            TotalMutualAidSaves = npcs.Sum(n => n.TimesHelpedOthers),
            TotalAiDecisions = totalAiDecisions,
            PreDisasterThoughtBudget = preDisasterThoughtBudget,
            PreDisasterThoughtsCompleted = preDisasterThoughtsCompleted,
            CrisisEvalCalls = crisisEvalCalls,
            CrisisEvalSkipped = crisisEvalSkipped,
            NotableInventions = kols != null ? new List<CraftedTool>(kols.NotableInventions) : new List<CraftedTool>(),
            TopFactions = factions,
            SurvivorProfiles = survivorProfiles,
            FinalCasualties = casualtyProfiles,
            CrisisPlanTitle = crisisPlan?.Title ?? string.Empty,
            CrisisSolvedSteps = crisisPlan?.SolvedStepCount ?? 0,
            CrisisTotalSteps = crisisPlan?.TotalStepCount ?? 0,
            CrisisSecretRevealLines = crisisPlan?.BuildEndgameSecretRevealLines() ?? new List<string>(),
            SaboteurRevealLines = saboteurRevealLines ?? new List<string>()
        };
    }

    private static (int Survivors, int Total) CountGroup(IReadOnlyList<NPCAgent> npcs, Func<NPCAgent, bool> pred)
    {
        int s = 0, t = 0;
        for (int i = 0; i < npcs.Count; i++)
        {
            if (!pred(npcs[i])) continue;
            t++;
            if (npcs[i].IsAlive) s++;
        }
        return (s, t);
    }
}
