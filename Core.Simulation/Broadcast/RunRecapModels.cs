using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Live;

namespace Core.Simulation.Broadcast;

public sealed record RecapTurningPoint(
    float SimHour,
    string TimeLabel,
    string Summary,
    int Weight);

public sealed record RecapMvpSummary(
    int NpcId,
    string Name,
    string Occupation,
    string Achievement,
    int Score,
    int CrisisSteps,
    int AidCount,
    int HelipadCount);

public sealed record RunRecapSnapshot(
    int Generation,
    string EndReason,
    string OutcomeTitle,
    bool IsVictory,
    int AliveCount,
    int TotalPopulation,
    float SurvivalRatePct,
    float ElapsedSimHours,
    float RealDurationMinutes,
    RecapMvpSummary? Mvp,
    IReadOnlyList<RecapTurningPoint> TurningPoints,
    int NewRelicsCount,
    IReadOnlyList<string> RelicCarrierSummaries,
    string RelicSummaryText);

/// <summary>
/// 纯 C# 确定性局间复盘构建器（零 LLM 调用，所有上屏摘要均经 BroadcastContentGuard 清洗）。
/// </summary>
public static class RunRecapBuilder
{
    /// <summary>
    /// 将终局状态枚举映射为直播复盘清晰标题。
    /// </summary>
    public static (string Title, bool IsVictory) ResolveOutcome(SimulationEndState endState, int aliveCount)
    {
        if (endState == SimulationEndState.DisasterAvertedVictory)
            return ("化解危机", true);
        if (endState == SimulationEndState.DisasterVictory || aliveCount <= 0)
            return ("文明覆灭", false);
        return ("撤离幸存", false);
    }

    public static string FormatCarrierLabel(RelicCarrierType carrier) => carrier switch
    {
        RelicCarrierType.ShelterCapsule => "掩体密封盒",
        RelicCarrierType.RadioBeacon => "无线电信标",
        RelicCarrierType.EntrustedNote => "托付手记",
        _ => "原址刻字"
    };

    /// <summary>
    /// 生成局间复盘快照；支持注入可选施救/停机坪统计字典以便确定性校验或外部累加器联动。
    /// </summary>
    public static RunRecapSnapshot Build(
        SimulationEngine engine,
        BroadcastEventBus? eventBus = null,
        float realDurationMinutes = 0f,
        BroadcastContentGuard? guard = null,
        IReadOnlyDictionary<int, int>? aidCountsOverride = null,
        IReadOnlyDictionary<int, int>? helipadCountsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var sanitizer = guard ?? new BroadcastContentGuard();

        int alive = Math.Max(0, engine.AliveCount);
        int totalPop = Math.Max(0, engine.Agents.Count);
        float survivalRate = totalPop > 0 ? alive * 100f / totalPop : 0f;
        var (outcomeTitle, isVictory) = ResolveOutcome(engine.EndState, alive);

        var mvp = SelectMvp(engine, sanitizer, aidCountsOverride, helipadCountsOverride);
        var turningPoints = ExtractTopTurningPoints(engine, eventBus, sanitizer);
        var (newRelicsCount, carrierSummaries, relicSummaryText) = BuildRelicSummary(engine);

        return new RunRecapSnapshot(
            Generation: Math.Max(1, engine.GenerationNumber),
            EndReason: engine.EndState.ToString(),
            OutcomeTitle: outcomeTitle,
            IsVictory: isVictory,
            AliveCount: alive,
            TotalPopulation: totalPop,
            SurvivalRatePct: survivalRate,
            ElapsedSimHours: MathF.Max(0f, engine.ElapsedSimHours),
            RealDurationMinutes: MathF.Max(0f, realDurationMinutes),
            Mvp: mvp,
            TurningPoints: turningPoints,
            NewRelicsCount: newRelicsCount,
            RelicCarrierSummaries: carrierSummaries,
            RelicSummaryText: sanitizer.SanitizeBroadcastText(relicSummaryText));
    }

    private static RecapMvpSummary? SelectMvp(
        SimulationEngine engine,
        BroadcastContentGuard guard,
        IReadOnlyDictionary<int, int>? aidCountsOverride,
        IReadOnlyDictionary<int, int>? helipadCountsOverride)
    {
        if (engine.Agents.Count == 0) return null;

        NPCAgent? best = null;
        int bestScore = int.MinValue;
        int bestCrisis = 0, bestAid = 0, bestPad = 0;

        for (int i = 0; i < engine.Agents.Count; i++)
        {
            var a = engine.Agents[i];
            int crisisSteps = Math.Max(0, a.CrisisContributionsCount);
            int aidCount = aidCountsOverride != null && aidCountsOverride.TryGetValue(a.Id, out int ao)
                ? Math.Max(0, ao)
                : CountMemoryMatches(a, "救治", "施救", "止血", "包扎", "分粮", "救助");
            int padCount = helipadCountsOverride != null && helipadCountsOverride.TryGetValue(a.Id, out int po)
                ? Math.Max(0, po)
                : CountMemoryMatches(a, "停机坪", "加油", "检修");
            int survivalScore = (a.IsAlive ? 50 : 0) + (a.HasEscapedRegion ? 20 : 0) + Math.Min(40, a.AiDecisionCount);

            // 严格优先级：解谜步数 > 救治/施救次数 > 停机坪抢修贡献 > 存活时长/活跃度
            int score = crisisSteps * 10000 + aidCount * 500 + padCount * 80 + survivalScore;
            if (score > bestScore || (score == bestScore && best != null && a.Id < best.Id))
            {
                bestScore = score;
                best = a;
                bestCrisis = crisisSteps;
                bestAid = aidCount;
                bestPad = padCount;
            }
        }

        if (best == null) return null;

        var parts = new List<string>(3);
        if (bestCrisis > 0) parts.Add($"推进解谜 {bestCrisis} 次");
        if (bestAid > 0) parts.Add($"救治/施救 {bestAid} 次");
        if (bestPad > 0) parts.Add($"支援停机坪 {bestPad} 次");
        if (parts.Count == 0)
            parts.Add(best.IsAlive ? "顽强存活至终局" : "坚守危局留痕");

        string achievement = guard.SanitizeBroadcastText(string.Join(" · ", parts));
        return new RecapMvpSummary(
            NpcId: best.Id,
            Name: guard.SanitizeBroadcastText(best.Name),
            Occupation: guard.SanitizeBroadcastText(best.Occupation),
            Achievement: achievement,
            Score: bestScore,
            CrisisSteps: bestCrisis,
            AidCount: bestAid,
            HelipadCount: bestPad);
    }

    private static int CountMemoryMatches(NPCAgent agent, params string[] keywords)
    {
        int count = 0;
        for (int i = 0; i < agent.Memories.Count; i++)
        {
            string s = agent.Memories[i].Summary;
            for (int k = 0; k < keywords.Length; k++)
            {
                if (s.Contains(keywords[k], StringComparison.Ordinal))
                {
                    count++;
                    break;
                }
            }
        }
        return count;
    }

    private static List<RecapTurningPoint> ExtractTopTurningPoints(
        SimulationEngine engine,
        BroadcastEventBus? eventBus,
        BroadcastContentGuard guard)
    {
        var candidates = new List<RecapTurningPoint>(16);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(float simHour, string rawSummary, int weight, string dedupeKey)
        {
            string clean = guard.SanitizeBroadcastText(rawSummary).Trim();
            if (string.IsNullOrEmpty(clean)) return;
            string normKey = string.IsNullOrWhiteSpace(dedupeKey) ? clean : $"{dedupeKey}:{clean}";
            if (!seen.Add(normKey)) return;
            if (clean.Length > 52) clean = clean[..51] + "…";
            candidates.Add(new RecapTurningPoint(simHour, $"T+{MathF.Max(0f, simHour):F1}h", clean, weight));
        }

        // 1. 优先采集 BroadcastEventBus 高分事件账本
        if (eventBus != null)
        {
            foreach (var ev in eventBus.RecentHighEvents)
            {
                int w = ev.BaseScore + ((int)ev.Tier * 20);
                // 过滤掉纯文本重复（同分类同标题只留权重最高一条）
                TryAdd(MathF.Max(0f, engine.ElapsedSimHours), ev.Headline, w, ev.CategoryKey);
            }
        }

        // 2. 补充局内时间线高光里程碑（确保即便无 eventBus 也能稳定生成 Top 3 转折点）
        for (int i = 0; i < engine.TimelineLog.Count; i++)
        {
            var step = engine.TimelineLog[i];
            int weight = step.Category switch
            {
                "危机化解" or "灾爆" or "终局" => 150,
                "停机坪" or "引擎预热" or "停机坪就绪" => 125,
                "阶段突破" or "破局" => 135,
                "暗流" or "破坏" => 130,
                _ => 90
            };
            TryAdd(step.SimHour, $"{step.Category}：{step.Summary}", weight, step.Category);
        }

        // 3. 补充暗流破坏真实事件
        for (int i = 0; i < engine.SabotageHistory.Count; i++)
        {
            var sab = engine.SabotageHistory[i];
            string sabNote = !string.IsNullOrWhiteSpace(sab.PublicTraceNote) ? sab.PublicTraceNote : sab.TargetSummary;
            TryAdd(sab.SimHour, $"暗流破坏：{sabNote}", 140, "sabotage");
        }

        // 按权重降序、时间升序稳定排序并按标准化文本二次去重取前 3 条
        var ordered = candidates
            .OrderByDescending(c => c.Weight)
            .ThenBy(c => c.SimHour)
            .ToList();

        var top3 = new List<RecapTurningPoint>(3);
        var finalDedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ordered.Count && top3.Count < 3; i++)
        {
            if (finalDedup.Add(ordered[i].Summary))
                top3.Add(ordered[i]);
        }
        return top3;
    }

    private static (int Count, List<string> Carriers, string SummaryText) BuildRelicSummary(SimulationEngine engine)
    {
        var relics = engine.CurrentRunCreatedRelics;
        int count = engine.LastRelicSettlement?.SettledRelics.Count ?? relics.Count;
        var carrierCounts = new Dictionary<RelicCarrierType, int>();

        if (engine.LastRelicSettlement != null && engine.LastRelicSettlement.SettledRelics.Count > 0)
        {
            foreach (var r in engine.LastRelicSettlement.SettledRelics)
                carrierCounts[r.CarrierType] = carrierCounts.GetValueOrDefault(r.CarrierType) + 1;
        }
        else
        {
            for (int i = 0; i < relics.Count; i++)
                carrierCounts[relics[i].CarrierType] = carrierCounts.GetValueOrDefault(relics[i].CarrierType) + 1;
        }

        var carrierList = carrierCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => (int)kv.Key)
            .Select(kv => $"{FormatCarrierLabel(kv.Key)}×{kv.Value}")
            .ToList();

        string summary = count > 0
            ? $"本局归档遗物 {count} 件（{string.Join(" · ", carrierList)}）"
            : "本局暂无新增传世遗物";
        return (count, carrierList, summary);
    }
}
