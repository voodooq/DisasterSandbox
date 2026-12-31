using Core.Simulation.Agents;
using Core.Simulation.Live;

namespace Core.Simulation.Narrative;

/// <summary>
/// 四段式人物成长弧光视觉阶段（严格只读推导，绝不强行篡改 AI 行动）
/// </summary>
public enum ArcStage : byte
{
    Arrival = 0,      // 初入危局
    Catalyst = 1,     // 首次触动
    TurningPoint = 2, // 心境蜕变
    Climax = 3        // 终局定格
}

public enum ArcEventKind : byte
{
    HelpOther = 0,
    BeHelped = 1,
    LootFood = 2,
    BeLooted = 3,
    ExchangeClue = 4,
    CraftTool = 5,
    AdvanceCrisis = 6,
    BecomeKol = 7,
    WitnessSabotage = 8,
    BeAccused = 9,
    ExpelledWrongly = 10,
    SurviveSevereInjury = 11,
    InheritTorch = 12,
    FinalSettlement = 13
}

public enum PovBondKind : byte
{
    Benefactor = 0, // 恩人
    Partner = 1,    // 搭档
    Rival = 2       // 疑犯/死对头
}

/// <summary>
/// 真实事件驱动的心境节拍（每代最多保留 6 条，均附真实 EventId 可回溯）
/// </summary>
public sealed record ArcBeat(
    int EventId,
    float SimHour,
    ArcEventKind Kind,
    ArcStage StageAfter,
    string Summary,
    int ResolveDelta,
    int EmpathyDelta,
    int TrustDelta,
    bool IsReversal);

/// <summary>
/// 主角极简动态羁绊签（每代最多展示 3 个）
/// </summary>
public sealed record PovBondEntry(
    PovBondKind Kind,
    int TargetNpcId,
    string TargetName,
    int Score,
    int SourceEventId)
{
    public string ShortPrefix => Kind switch
    {
        PovBondKind.Benefactor => "恩",
        PovBondKind.Partner => "搭",
        _ => "疑"
    };
}

/// <summary>
/// 确定性传记级摘要（零 LLM 编造，每句均有真实 EventId 溯源）
/// </summary>
public sealed record PovBiography(
    string ArcTitle,
    string OpeningLine,
    string TurningLine,
    string EndingLine,
    int Generation,
    string HolderName,
    IReadOnlyList<int> EvidenceEventIds);

/// <summary>
/// 四段式成长弧光状态机（三轴 Resolve / Empathy / TrustInCity 严格钳制在 0~100）
/// </summary>
public sealed class ProtagonistArcState
{
    public const int MaxBeatsPerGeneration = 6;
    private readonly List<ArcBeat> _beats = new(MaxBeatsPerGeneration);
    private readonly BroadcastContentGuard _guard = new();
    private int _nextEventId = 1;
    private bool _severeInjuryAwarded;

    public int Resolve { get; private set; } = 50;
    public int Empathy { get; private set; } = 50;
    public int TrustInCity { get; private set; } = 50;
    public float InitialAltruism { get; private set; } = 0.5f;
    public ProtagonistArchetype InitialArchetype { get; private set; } = ProtagonistArchetype.None;
    public ArcStage Stage { get; private set; } = ArcStage.Arrival;
    public IReadOnlyList<ArcBeat> Beats => _beats;
    public bool HasReversalBeat => _beats.Any(b => b.IsReversal);
    public bool ReachedLowHealth { get; set; }
    public bool HelpedSomeone { get; private set; }
    public bool LootedSomeone { get; private set; }
    public bool WasWronglyExpelled { get; private set; }
    public bool AdvancedCrisis { get; private set; }

    public void InitializeFromAgent(NPCAgent agent, ProtagonistArchetype archetype, bool inheritedFromPrev = false, float simHour = 0f)
    {
        _beats.Clear();
        _nextEventId = 1;
        _severeInjuryAwarded = false;
        ReachedLowHealth = false;
        HelpedSomeone = false;
        LootedSomeone = false;
        WasWronglyExpelled = false;
        AdvancedCrisis = false;
        InitialArchetype = archetype;
        InitialAltruism = agent.Traits.Altruism;
        Stage = ArcStage.Arrival;

        Resolve = Math.Clamp((int)MathF.Round(32f + agent.Traits.Resilience * 46f + (1f - agent.Traits.RiskAversion) * 16f), 0, 100);
        Empathy = Math.Clamp((int)MathF.Round(15f + agent.Traits.Altruism * 72f), 0, 100);
        TrustInCity = Math.Clamp((int)MathF.Round(24f + agent.Traits.AuthorityTrust * 36f + (1f - agent.Traits.Skepticism) * 32f), 0, 100);

        if (inheritedFromPrev)
            RecordEvent(ArcEventKind.InheritTorch, simHour, "接过前任火种遗念", out _);
    }

    public int AllocateExternalEventId() => _nextEventId++;

    /// <summary>
    /// 按真实模拟事件确定性推进心境三轴与阶段；若触发新阶段或高权反转返回 true
    /// </summary>
    public bool RecordEvent(ArcEventKind kind, float simHour, string rawSummary, out ArcBeat beat)
    {
        if (kind == ArcEventKind.SurviveSevereInjury && _severeInjuryAwarded)
        {
            beat = new ArcBeat(0, simHour, kind, Stage, string.Empty, 0, 0, 0, false);
            return false;
        }

        int dResolve = 0, dEmpathy = 0, dTrust = 0;
        bool isReversal = false;
        string defaultSummary = rawSummary;

        switch (kind)
        {
            case ArcEventKind.HelpOther:
                dResolve = 8; dEmpathy = 12; dTrust = 6;
                HelpedSomeone = true;
                if (InitialAltruism < 0.35f)
                {
                    isReversal = true;
                    dEmpathy += 8;
                    defaultSummary = "打破私心首次救人";
                }
                break;
            case ArcEventKind.BeHelped:
                dResolve = 4; dEmpathy = 10; dTrust = 14;
                break;
            case ArcEventKind.LootFood:
                dResolve = 2; dEmpathy = -14; dTrust = -12;
                LootedSomeone = true;
                if (InitialAltruism >= 0.70f)
                {
                    isReversal = true;
                    defaultSummary = "信念动摇出手抢粮";
                }
                break;
            case ArcEventKind.BeLooted:
                dResolve = -4; dEmpathy = -6; dTrust = -22;
                break;
            case ArcEventKind.ExchangeClue:
                dResolve = 4; dEmpathy = 4; dTrust = 8;
                break;
            case ArcEventKind.CraftTool:
                dResolve = 12; dEmpathy = 2; dTrust = 2;
                break;
            case ArcEventKind.AdvanceCrisis:
                dResolve = 14; dEmpathy = 8; dTrust = 12;
                AdvancedCrisis = true;
                if (InitialAltruism < 0.35f)
                {
                    isReversal = true;
                    defaultSummary = "放下自保挺身破局";
                }
                break;
            case ArcEventKind.BecomeKol:
                dResolve = 16; dEmpathy = 8; dTrust = 10;
                break;
            case ArcEventKind.WitnessSabotage:
                dResolve = 4; dEmpathy = -2; dTrust = -18;
                break;
            case ArcEventKind.BeAccused:
                dResolve = -2; dEmpathy = -4; dTrust = -16;
                break;
            case ArcEventKind.ExpelledWrongly:
                dResolve = -6; dEmpathy = -12; dTrust = -30;
                WasWronglyExpelled = true;
                isReversal = true;
                defaultSummary = "惨遭错判逐出队伍";
                break;
            case ArcEventKind.SurviveSevereInjury:
                _severeInjuryAwarded = true;
                dResolve = 18; dEmpathy = 4; dTrust = 0;
                break;
            case ArcEventKind.InheritTorch:
                dResolve = 14; dEmpathy = 8; dTrust = 6;
                break;
            case ArcEventKind.FinalSettlement:
                break;
        }

        Resolve = Math.Clamp(Resolve + dResolve, 0, 100);
        Empathy = Math.Clamp(Empathy + dEmpathy, 0, 100);
        TrustInCity = Math.Clamp(TrustInCity + dTrust, 0, 100);

        ArcStage prevStage = Stage;
        if (kind == ArcEventKind.FinalSettlement)
        {
            Stage = ArcStage.Climax;
        }
        else if (isReversal || kind is ArcEventKind.AdvanceCrisis or ArcEventKind.BecomeKol or ArcEventKind.SurviveSevereInjury
                 || (Stage == ArcStage.Catalyst && _beats.Count >= 2 && (Resolve >= 82 || TrustInCity <= 18 || Empathy >= 82)))
        {
            if (Stage < ArcStage.TurningPoint) Stage = ArcStage.TurningPoint;
        }
        else if (Stage == ArcStage.Arrival && kind != ArcEventKind.InheritTorch)
        {
            Stage = ArcStage.Catalyst;
        }

        string cleanSummary = SanitizeBeatSummary(string.IsNullOrWhiteSpace(defaultSummary) ? rawSummary : defaultSummary);
        int eventId = _nextEventId++;
        beat = new ArcBeat(eventId, simHour, kind, Stage, cleanSummary, dResolve, dEmpathy, dTrust, isReversal);

        if (kind != ArcEventKind.FinalSettlement)
        {
            _beats.Add(beat);
            if (_beats.Count > MaxBeatsPerGeneration)
                _beats.RemoveAt(0);
        }

        return Stage != prevStage || isReversal || kind != ArcEventKind.ExchangeClue;
    }

    public static string GetStageDisplayName(ArcStage stage) => stage switch
    {
        ArcStage.Arrival => "初入危局",
        ArcStage.Catalyst => "首次触动",
        ArcStage.TurningPoint => "心境蜕变",
        _ => "终局定格"
    };

    private string SanitizeBeatSummary(string raw)
    {
        string clean = _guard.SanitizeBroadcastText(raw ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (clean.Length == 0) clean = "经历关键局势转折";
        return clean.Length > 16 ? clean[..16] : clean;
    }
}

/// <summary>
/// 主角极简动态羁绊追踪器（仅基于真实互动计数，最多产出 3 个羁绊签）
/// </summary>
public sealed class PovBondTracker
{
    private sealed class BondSlot
    {
        public int TargetNpcId;
        public string TargetName = string.Empty;
        public int BenefactorScore;
        public int PartnerScore;
        public int RivalScore;
        public int LastEventId;
    }

    private readonly Dictionary<int, BondSlot> _slots = new();
    private readonly BroadcastContentGuard _guard = new();

    public void Reset() => _slots.Clear();

    public void RecordInteraction(PovBondKind kind, int targetNpcId, string targetName, int weight, int sourceEventId)
    {
        if (targetNpcId < 0 || string.IsNullOrWhiteSpace(targetName) || weight <= 0)
            return;

        if (!_slots.TryGetValue(targetNpcId, out var slot))
        {
            slot = new BondSlot
            {
                TargetNpcId = targetNpcId,
                TargetName = SanitizeName(targetName)
            };
            _slots[targetNpcId] = slot;
        }
        else if (!string.IsNullOrWhiteSpace(targetName))
        {
            slot.TargetName = SanitizeName(targetName);
        }

        switch (kind)
        {
            case PovBondKind.Benefactor: slot.BenefactorScore += weight; break;
            case PovBondKind.Partner: slot.PartnerScore += weight; break;
            case PovBondKind.Rival: slot.RivalScore += weight; break;
        }
        slot.LastEventId = sourceEventId;
    }

    public List<PovBondEntry> GetTopBonds(int maxCount = 3)
    {
        int cap = Math.Clamp(maxCount, 1, 3);
        var result = new List<PovBondEntry>(cap);
        var usedIds = new HashSet<int>();

        // 优先每类选 1 位最强代表（恩人 -> 搭档 -> 疑犯）
        TryPick(PovBondKind.Benefactor, s => s.BenefactorScore);
        TryPick(PovBondKind.Partner, s => s.PartnerScore);
        TryPick(PovBondKind.Rival, s => s.RivalScore);

        // 若不足 3 个，按总分补齐剩余关系
        if (result.Count < cap)
        {
            foreach (var s in _slots.Values.Where(x => !usedIds.Contains(x.TargetNpcId))
                .OrderByDescending(x => x.BenefactorScore + x.PartnerScore + x.RivalScore)
                .ThenBy(x => x.TargetNpcId))
            {
                if (result.Count >= cap) break;
                PovBondKind domKind = s.RivalScore >= s.BenefactorScore && s.RivalScore >= s.PartnerScore && s.RivalScore > 0
                    ? PovBondKind.Rival
                    : (s.BenefactorScore >= s.PartnerScore && s.BenefactorScore > 0 ? PovBondKind.Benefactor : PovBondKind.Partner);
                int score = Math.Max(s.BenefactorScore, Math.Max(s.PartnerScore, s.RivalScore));
                if (score <= 0) continue;
                result.Add(new PovBondEntry(domKind, s.TargetNpcId, s.TargetName, score, s.LastEventId));
                usedIds.Add(s.TargetNpcId);
            }
        }
        return result;

        void TryPick(PovBondKind kind, Func<BondSlot, int> selector)
        {
            if (result.Count >= cap) return;
            var best = _slots.Values
                .Where(x => !usedIds.Contains(x.TargetNpcId) && selector(x) > 0)
                .OrderByDescending(selector)
                .ThenBy(x => x.TargetNpcId)
                .FirstOrDefault();
            if (best == null) return;
            result.Add(new PovBondEntry(kind, best.TargetNpcId, best.TargetName, selector(best), best.LastEventId));
            usedIds.Add(best.TargetNpcId);
        }
    }

    private string SanitizeName(string raw)
    {
        string clean = _guard.SanitizeBroadcastText(raw).Trim();
        return clean.Length > 6 ? clean[..6] : clean;
    }
}

/// <summary>
/// 确定性弧光称号、三段式传记摘要与 <=55 字 LLM arcContext 构造器（零幻觉、证据唯一）
/// </summary>
public static class PovBiographyBuilder
{
    public static PovBiography Build(
        NPCAgent holder,
        ProtagonistArcState arc,
        int generation,
        bool survived,
        bool relayed,
        string deathCauseLabel,
        IReadOnlyList<PovBondEntry> bonds)
    {
        var guard = new BroadcastContentGuard();
        var spec = ProtagonistArchetypeSpec.Get(arc.InitialArchetype);
        string archName = spec?.DisplayName ?? "普通市民";

        string arcTitle;
        if (arc.WasWronglyExpelled && !survived)
            arcTitle = "冤死吹哨人";
        else if (arc.InitialAltruism < 0.35f && (arc.HelpedSomeone || arc.AdvancedCrisis))
            arcTitle = "打破私心的囤粮客";
        else if (arc.InitialArchetype == ProtagonistArchetype.SelflessMedic && (arc.HelpedSomeone || relayed))
            arcTitle = "逆行孤勇者";
        else if (arc.InitialArchetype == ProtagonistArchetype.VeteranElder && (survived || arc.AdvancedCrisis))
            arcTitle = "危局定海针";
        else if (generation > 1 && (arc.AdvancedCrisis || arc.HelpedSomeone || survived))
            arcTitle = "薪火接棒人";
        else if (arc.Empathy <= 28 && !arc.HelpedSomeone && !survived)
            arcTitle = "至死独行客";
        else if (arc.AdvancedCrisis && survived)
            arcTitle = "破局先行者";
        else if (survived)
            arcTitle = "绝境幸存者";
        else
            arcTitle = $"{archName}·谢幕";

        string opening = guard.SanitizeBroadcastText($"开局：第{Math.Max(1, generation)}代{holder.Name}({archName})入局");

        var turningBeat = arc.Beats.LastOrDefault(b => b.IsReversal)
                          ?? arc.Beats.LastOrDefault(b => b.StageAfter >= ArcStage.TurningPoint)
                          ?? arc.Beats.LastOrDefault();
        string turning = turningBeat != null
            ? guard.SanitizeBroadcastText($"转折：T+{turningBeat.SimHour:F1}h {turningBeat.Summary}")
            : "转折：局势逼仄中始终坚守本心";

        string endDesc = survived
            ? (holder.HasEscapedRegion ? "乘机脱离获救" : "坚守至终局幸存")
            : (relayed ? $"因{deathCauseLabel}阵亡，薪火传予下代" : $"因{deathCauseLabel}陨落");
        string ending = guard.SanitizeBroadcastText($"终局：{endDesc}");

        var evidenceIds = new List<int>(4);
        if (turningBeat != null && turningBeat.EventId > 0) evidenceIds.Add(turningBeat.EventId);
        foreach (var b in arc.Beats.TakeLast(2))
            if (b.EventId > 0 && !evidenceIds.Contains(b.EventId))
                evidenceIds.Add(b.EventId);
        foreach (var bond in bonds.Take(2))
            if (bond.SourceEventId > 0 && !evidenceIds.Contains(bond.SourceEventId))
                evidenceIds.Add(bond.SourceEventId);

        return new PovBiography(
            guard.SanitizeBroadcastText(arcTitle),
            opening,
            turning,
            ending,
            Math.Max(1, generation),
            guard.SanitizeBroadcastText(holder.Name),
            evidenceIds);
    }

    /// <summary>
    /// 构造注入当前 POV 主角单次 user JSON 的极简 arcContext（硬控总字符 <= 55 字，绝不造成 Prompt 膨胀）
    /// </summary>
    public static object BuildArcContextForPrompt(ProtagonistArcState arc, PovBondTracker bonds)
    {
        string stageName = ProtagonistArcState.GetStageDisplayName(arc.Stage);
        var lastShiftBeat = arc.Beats.LastOrDefault(b => b.IsReversal) ?? arc.Beats.LastOrDefault();
        string? recentShift = lastShiftBeat?.Summary;
        if (!string.IsNullOrWhiteSpace(recentShift) && recentShift.Length > 14)
            recentShift = recentShift[..14];

        var topTwo = bonds.GetTopBonds(2);
        string? bondSummary = topTwo.Count == 0
            ? null
            : string.Join(",", topTwo.Select(b => $"{b.ShortPrefix}:{b.TargetName}"));
        if (!string.IsNullOrWhiteSpace(bondSummary) && bondSummary.Length > 20)
            bondSummary = bondSummary[..20];

        return new
        {
            stage = stageName,
            recentShift = string.IsNullOrWhiteSpace(recentShift) ? null : recentShift,
            bonds = bondSummary
        };
    }
}
