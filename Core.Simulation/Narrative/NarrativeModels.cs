using Core.Simulation.Agents;

namespace Core.Simulation.Narrative;

/// <summary>
/// C# 确定性决策证据记录（严禁 LLM 编造原因）：
/// 记录每一次关键行动的客观触发状态快照，供故事卡与战报 100% 回溯验证。
/// </summary>
public sealed record DecisionTrace(
    float SimHour,
    float CountdownHour,
    int NpcId,
    string NpcName,
    string ActionLabel,
    float HealthPct,
    float SuppliesDays,
    float PanicPct,
    float LocalHazardPct,
    string MoveTargetLabel,
    string EvidenceSummary);

/// <summary>
/// 灾难物理因果账本条目（DisasterCausalityLedger）：直出客观物理事件链。
/// </summary>
public sealed record DisasterCausalityEntry(
    float SimHour,
    string Category,
    string Subject,
    string MetricChange,
    string ObjectiveCause);

/// <summary>
/// 叙事层只读焦点候选（绝不修改 LLMScheduler 调度权重或任何物理数值！）
/// </summary>
public sealed record NarrativeFocusArc(
    int NpcId,
    string NpcName,
    string RoleBadge,
    string ArcTag,
    int PriorityScore,
    string ShortStatusText);

/// <summary>
/// 只读叙事导演 v1（Phase 2 核心模块）：
/// 1. 严格遵守三层解耦：只读 SimulationEngine 状态，绝不改动任何 NPC 坐标、资源或调度公平权重；
/// 2. 维护 3~5 名动态焦点主角池（优先老兵/KOL/当前破局骨干/持装备者/受困待救者），同屏强提示最多 3 个；
/// 3. 沉淀可验证的 DecisionTrace 与 DisasterCausalityLedger。
/// </summary>
public sealed class NarrativeDirector
{
    public const int MaxFocusPoolSize = 5;
    public const int MaxSimultaneousCallouts = 3;

    private readonly List<DecisionTrace> _decisionTraces = new(256);
    private readonly List<DisasterCausalityEntry> _causalityLedger = new(256);

    public IReadOnlyList<DecisionTrace> DecisionTraces => _decisionTraces;
    public IReadOnlyList<DisasterCausalityEntry> CausalityLedger => _causalityLedger;
    public IReadOnlyList<NarrativeFocusArc> ActiveFocusPool { get; private set; } = Array.Empty<NarrativeFocusArc>();

    public void Reset()
    {
        _decisionTraces.Clear();
        _causalityLedger.Clear();
        ActiveFocusPool = Array.Empty<NarrativeFocusArc>();
    }

    public void RecordDecisionTrace(SimulationEngine engine, NPCAgent npc, string actionLabel, string targetLabel, string evidence)
    {
        if (_decisionTraces.Count >= 512)
            _decisionTraces.RemoveAt(0);
        float haz = engine.Grid.SampleHazardAt(npc.X, npc.Z);
        _decisionTraces.Add(new DecisionTrace(
            engine.ElapsedSimHours,
            engine.RemainingCountdownHours,
            npc.Id,
            $"{npc.Occupation}{npc.Name}",
            actionLabel,
            MathF.Round(npc.Health * 100f, 0),
            MathF.Round(npc.SuppliesDays, 1),
            MathF.Round(npc.Panic * 100f, 0),
            MathF.Round(haz * 100f, 0),
            targetLabel,
            evidence));
    }

    public void RecordCausality(float simHour, string category, string subject, string metricChange, string objectiveCause)
    {
        if (_causalityLedger.Count >= 512)
            _causalityLedger.RemoveAt(0);
        _causalityLedger.Add(new DisasterCausalityEntry(simHour, category, subject, metricChange, objectiveCause));
    }

    /// <summary>
    /// 只读刷新 3~5 名动态焦点主角池（严禁写入任何 NPC 或调度器状态！）
    /// </summary>
    public IReadOnlyList<NarrativeFocusArc> RefreshFocusPool(SimulationEngine engine)
    {
        var scored = new List<NarrativeFocusArc>(engine.Agents.Count);
        for (int i = 0; i < engine.Agents.Count; i++)
        {
            var a = engine.Agents[i];
            if (!a.IsAlive) continue;

            int score = 0;
            bool isVeteran = a.VeteranLessons.Count > 0;
            string roleBadge = isVeteran ? "老兵" : (a.IsKol ? "领袖" : string.Empty);
            string arcTag = "求生观察";

            if (a.CrisisContributionsCount > 0)
            {
                score += 45 + a.CrisisContributionsCount * 8;
                arcTag = "破局骨干";
            }
            if (a.IsKol)
            {
                score += 38 + Math.Min(20, a.FollowerCount * 4);
                if (arcTag == "求生观察") arcTag = "阵营领袖";
            }
            if (isVeteran)
            {
                score += 30;
                if (arcTag == "求生观察") arcTag = "前世老兵";
            }
            if (a.EquippedTool != null)
            {
                score += 22;
                if (arcTag == "求生观察") arcTag = "持械探索";
            }
            if (a.IsTrapped || a.IsBleeding)
            {
                score += 36;
                arcTag = "险境待援";
            }
            if (a.IsBoardedEvacAircraft)
            {
                score += 25;
                arcTag = "机坪候飞";
            }

            if (score <= 0) continue;
            scored.Add(new NarrativeFocusArc(
                a.Id,
                $"{a.Occupation}{a.Name}",
                roleBadge,
                arcTag,
                score,
                $"血{a.Health * 100:F0}%·粮{a.SuppliesDays:F1}天"));
        }

        ActiveFocusPool = scored
            .OrderByDescending(x => x.PriorityScore)
            .ThenBy(x => x.NpcId)
            .Take(MaxFocusPoolSize)
            .ToArray();
        return ActiveFocusPool;
    }

    public IReadOnlyList<NarrativeFocusArc> GetTopCallouts()
        => ActiveFocusPool.Count <= MaxSimultaneousCallouts
            ? ActiveFocusPool
            : ActiveFocusPool.Take(MaxSimultaneousCallouts).ToArray();
}
