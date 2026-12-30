using Core.Simulation.Agents;
using Core.Simulation.World;

namespace Core.Simulation.Broadcast;

public sealed record BroadcastSuspectSlot(
    int SlotNumber, // 1..6 对应 #查1 ~ #查6
    int NpcId,
    string DisplayName,
    string Occupation);

public sealed record BroadcastHudSnapshot(
    string DisasterTitle,
    string CountdownLabel,
    bool IsPostDisaster,
    int AliveCount,
    int TotalCount,
    int SolvedSteps,
    int TotalSteps,
    string SegmentedClueBar,
    int HelipadBoarded,
    int HelipadCapacity,
    float HelipadFuelPct,
    string HelipadTag,
    string SituationLineZh,
    string ComplianceBadgeText,
    bool ShowMysteryTab,
    string FlipCardPageTitle,
    string FlipCardLine1,
    string FlipCardLine2,
    IReadOnlyList<BroadcastSuspectSlot> SuspectSlots,
    float OverallCrisisProgressPct = 0f,
    int ActiveStepProgressPct = 0);

/// <summary>
/// P2 L0 状态快照、规则模板解说词与合规去敏互动卡文案构建器：
/// - 严禁出现“押注/竞猜/#猜”等敏感字样，统一使用「全民破案 · 发 #查1~#查6」；
/// - 本局未开启暗流模式（0 内奸）时自动隐藏嫌疑榜页签；
/// - 本地/Mock 模式零成本生成规则模板旁白（0 扣时）。
/// </summary>
public static class BroadcastStateBuilder
{
    public const string ComplianceDeclaration = "🤖 AI实时推演沙盒·虚拟内容";
    public const string MysteryCardTitle = "🕵️ 全民破案 · 发 #查1~#6";
    public const string PullCardTitle = "⚔️ 直播互动 · 口令与切镜";

    public static string BuildSegmentedClueBar(int solved, int total)
    {
        int safeTotal = Math.Clamp(total, 1, 6);
        int safeSolved = Math.Clamp(solved, 0, safeTotal);
        return new string('■', safeSolved) + new string('□', safeTotal - safeSolved);
    }

    /// <summary>
    /// 生成最多 6 名混编头号嫌疑候选（含真实内奸与高活跃平民，绝不剧透真凶）；无内奸局返回空列表并自动隐藏页签
    /// </summary>
    public static List<BroadcastSuspectSlot> BuildMysterySuspectSlots(SimulationEngine engine)
    {
        var result = new List<BroadcastSuspectSlot>(6);
        if (engine.Config.SaboteurMode == SaboteurMode.Off)
            return result;

        var saboteurs = engine.Agents.Where(a => a.IsSaboteur).ToList();
        if (saboteurs.Count == 0)
            return result;

        var pool = new List<NPCAgent>(6);
        var used = new HashSet<int>();
        foreach (var s in saboteurs)
        {
            if (pool.Count >= 6) break;
            if (used.Add(s.Id)) pool.Add(s);
        }

        // 混编高活跃平民/KOL 作为烟雾弹，防止泄露真凶位置
        var decoys = engine.Agents
            .Where(a => !a.IsSaboteur && a.IsAlive)
            .OrderByDescending(a => (a.IsKol ? 20 : 0) + a.KnownClues.Count * 3 + a.AiDecisionCount)
            .ThenBy(a => a.Id)
            .ToList();
        foreach (var d in decoys)
        {
            if (pool.Count >= 6) break;
            if (used.Add(d.Id)) pool.Add(d);
        }

        // 确定性乱序洗牌（基于本局种子）
        var rng = new Random(engine.Config.Seed ^ 0x41A7C);
        for (int i = pool.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }

        for (int i = 0; i < pool.Count; i++)
        {
            var a = pool[i];
            result.Add(new BroadcastSuspectSlot(i + 1, a.Id, a.Name, a.Occupation));
        }
        return result;
    }

    public static BroadcastHudSnapshot BuildSnapshot(
        SimulationEngine engine,
        string disasterTitle,
        IReadOnlyList<BroadcastSuspectSlot> suspectSlots,
        int flipPageIndex,
        DateTimeOffset nowLocal)
    {
        int alive = engine.AliveCount;
        int total = engine.Agents.Count;
        int solved = engine.CrisisPlan?.SolvedStepCount ?? 0;
        int totalSteps = engine.CrisisPlan?.TotalStepCount ?? 3;
        float overallPct = 0f;
        int activeStepPct = 0;
        if (engine.CrisisPlan != null)
        {
            if (engine.CrisisPlan.IsFullySolved)
            {
                overallPct = 100f;
                activeStepPct = 100;
            }
            else
            {
                overallPct = engine.CrisisPlan.ComputeOverallProgressRatio() * 100f;
                var activeStep = engine.CrisisPlan.GetCurrentActiveStep();
                activeStepPct = activeStep != null ? Math.Clamp(activeStep.ProgressPercent, 0, 100) : 0;
            }
        }
        bool postDisaster = engine.RemainingCountdownHours <= 0f;
        string cdLabel = postDisaster
            ? $"T+{MathF.Abs(engine.RemainingCountdownHours):F1}h"
            : $"T-{engine.RemainingCountdownHours:F1}h";

        string padTag = engine.Helipad.State switch
        {
            EvacAircraftState.Departed => "已起飞",
            EvacAircraftState.Destroyed => "已损毁",
            EvacAircraftState.WarmingUp => "预热中",
            EvacAircraftState.ReadyBoarding => "可登机",
            _ => $"{engine.Helipad.FuelPercent:F0}%"
        };

        string sabTag = engine.SabotageHistory.Count > 0
            ? $" ｜ 暗流已出手 {engine.SabotageHistory.Count} 次"
            : string.Empty;
        string situation = postDisaster
            ? $"灾后求生 · 存活 {alive}/{total} ｜ 机坪 {engine.Helipad.BoardedNpcIds.Count}/{engine.Helipad.Capacity}{sabTag}"
            : $"距灾爆 {engine.RemainingCountdownHours:F1}h ｜ 线索 {solved}/{totalSteps} ｜ 机坪 {engine.Helipad.BoardedNpcIds.Count}/{engine.Helipad.Capacity}{sabTag}";

        bool showMystery = suspectSlots.Count > 0 && engine.Config.SaboteurMode != SaboteurMode.Off;
        bool showMysteryNow = showMystery && (flipPageIndex % 2 == 0);

        string cardTitle;
        string line1;
        string line2;
        if (showMysteryNow)
        {
            cardTitle = MysteryCardTitle;
            var firstHalf = suspectSlots.Take(3).Select(s => $"#{s.SlotNumber}{s.DisplayName}");
            var secondHalf = suspectSlots.Skip(3).Take(3).Select(s => $"#{s.SlotNumber}{s.DisplayName}");
            line1 = string.Join(" · ", firstHalf);
            line2 = string.Join(" · ", secondHalf);
        }
        else
        {
            cardTitle = PullCardTitle;
            line1 = "助威: 发 #蓝 护城 / #红 暗流";
            line2 = "切镜: 7机坪 · 8领袖 · 9焦点";
        }

        string clockBadge = $"{ComplianceDeclaration} · {nowLocal:HH:mm:ss}";
        return new BroadcastHudSnapshot(
            DisasterTitle: disasterTitle,
            CountdownLabel: cdLabel,
            IsPostDisaster: postDisaster,
            AliveCount: alive,
            TotalCount: total,
            SolvedSteps: solved,
            TotalSteps: totalSteps,
            SegmentedClueBar: BuildSegmentedClueBar(solved, totalSteps),
            HelipadBoarded: engine.Helipad.BoardedNpcIds.Count,
            HelipadCapacity: engine.Helipad.Capacity,
            HelipadFuelPct: engine.Helipad.FuelPercent,
            HelipadTag: padTag,
            SituationLineZh: situation,
            ComplianceBadgeText: clockBadge,
            ShowMysteryTab: showMystery,
            FlipCardPageTitle: cardTitle,
            FlipCardLine1: line1,
            FlipCardLine2: line2,
            SuspectSlots: suspectSlots,
            OverallCrisisProgressPct: overallPct,
            ActiveStepProgressPct: activeStepPct);
    }

    /// <summary>
    /// 零成本规则模板解说旁白（本地/Mock 模式或云端故障时自动静默降级，严格 0 扣时）
    /// </summary>
    public static string BuildRuleBasedNarration(SimulationEngine engine, IReadOnlyList<BroadcastEvent> recentHighEvents)
    {
        if (recentHighEvents.Count > 0)
            return recentHighEvents[0].FormattedHeadline;

        int solved = engine.CrisisPlan?.SolvedStepCount ?? 0;
        int total = engine.CrisisPlan?.TotalStepCount ?? 3;
        if (engine.RemainingCountdownHours <= 0f)
            return $"灾难正在蔓延，城内仅余 {engine.AliveCount} 位幸存者奋力自救！";
        if (engine.SabotageHistory.Count > 0)
            return $"距灾爆仅剩 {engine.RemainingCountdownHours:F1} 小时，暗流已出手 {engine.SabotageHistory.Count} 次，局势愈发紧绷！";
        if (engine.Helipad.BoardedNpcIds.Count > 0 || engine.Helipad.State == EvacAircraftState.WarmingUp)
            return $"城郊停机坪已登机 {engine.Helipad.BoardedNpcIds.Count}/{engine.Helipad.Capacity} 人，最后席位争夺白热化！";
        return $"距灾爆还有 {engine.RemainingCountdownHours:F1} 小时，线索进展 {solved}/{total}，市民正分头协作排查。";
    }
}
