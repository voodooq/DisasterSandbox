using System.Text;
using Core.Simulation.Agents;
using Core.Simulation.Disasters;

namespace Core.Simulation.Crises;

/// <summary>
/// 按灾难物理覆盖率、伤害维度与是否双灾复合自动映射的 4 档危机复杂度等级：
/// 烈度越高，隐藏化解步骤越多（3~6 步）、初始线索与待证伪噪点越分散、最终全城物理部署耗时越长，
/// 全靠真实线索发掘、现场 28m 实体协同、跨人接力与 KOL 统领逐步推进！
/// </summary>
public enum CrisisComplexityTier : byte
{
    Tier1_LocalAnomaly = 1,   // Ⅰ 级 · 局部异常（单灾，<55% 覆盖，3步 / 8线索含1噪点 / 部署1.5h）
    Tier2_RegionalCrisis = 2, // Ⅱ 级 · 广域重灾（单灾，55%~75% 或高多维伤害，4步 / 12线索含2噪点 / 部署2.2h）
    Tier3_CityExtinction = 3, // Ⅲ 级 · 灭城危局（>75% 或双灾复合，5步 / 15线索含3噪点 / 部署2.8h）
    Tier4_Apocalypse = 4      // Ⅳ 级 · 灭世天灾（>85% 极高杀伤双灾复合，6步 / 18线索含4噪点 / 部署3.5h）
}

/// <summary>
/// 灾难物理烈度对应的动态解谜规模、现场协作门槛与最终全城物理部署耗时参数
/// </summary>
public sealed record CrisisDifficultySpec(
    CrisisComplexityTier Tier,
    string TierLabel,
    int StepCount,
    int InitialClueCount,
    int NoiseClueCount,
    int SingleAttemptProgressCap,
    float FinalDeploymentHours,
    int MinExecutionResponders,
    int MaxPublicClues,
    float StepCooldownHours = 0f,
    int RequiredKolFollowers = 2,
    int RequiredFinalTools = 1)
{
    public static CrisisDifficultySpec ForTier(CrisisComplexityTier tier) => tier switch
    {
        CrisisComplexityTier.Tier1_LocalAnomaly => new CrisisDifficultySpec(
            tier, "Ⅰ级·局部异常", StepCount: 3, InitialClueCount: 8, NoiseClueCount: 1,
            SingleAttemptProgressCap: 24, FinalDeploymentHours: 1.5f, MinExecutionResponders: 2, MaxPublicClues: 10,
            StepCooldownHours: 0f, RequiredKolFollowers: 2, RequiredFinalTools: 1),
        CrisisComplexityTier.Tier2_RegionalCrisis => new CrisisDifficultySpec(
            tier, "Ⅱ级·广域重灾", StepCount: 4, InitialClueCount: 12, NoiseClueCount: 2,
            SingleAttemptProgressCap: 22, FinalDeploymentHours: 2.2f, MinExecutionResponders: 3, MaxPublicClues: 14,
            StepCooldownHours: 0f, RequiredKolFollowers: 3, RequiredFinalTools: 1),
        CrisisComplexityTier.Tier3_CityExtinction => new CrisisDifficultySpec(
            tier, "Ⅲ级·灭城危局", StepCount: 5, InitialClueCount: 15, NoiseClueCount: 3,
            SingleAttemptProgressCap: 20, FinalDeploymentHours: 2.8f, MinExecutionResponders: 4, MaxPublicClues: 16,
            StepCooldownHours: 0f, RequiredKolFollowers: 4, RequiredFinalTools: 2),
        _ => new CrisisDifficultySpec(
            CrisisComplexityTier.Tier4_Apocalypse, "Ⅳ级·灭世天灾", StepCount: 6, InitialClueCount: 18, NoiseClueCount: 4,
            SingleAttemptProgressCap: 18, FinalDeploymentHours: 3.5f, MinExecutionResponders: 5, MaxPublicClues: 18,
            StepCooldownHours: 0f, RequiredKolFollowers: 5, RequiredFinalTools: 2)
    };
}

/// <summary>
/// 依据本局真实物理灾难参数自动计算危机烈度档位（零人工干预，灾难体量直接决定解谜复杂度）
/// </summary>
public static class CrisisComplexityCalculator
{
    public static CrisisDifficultySpec Evaluate(IReadOnlyList<IDisasterModule> disasters)
    {
        if (disasters == null || disasters.Count == 0)
            return CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier1_LocalAnomaly);

        bool isCompound = disasters.Count >= 2;
        float maxCoverage = 0.50f;
        float maxDamageWeightSum = 0f;

        for (int i = 0; i < disasters.Count; i++)
        {
            if (disasters[i] is ProceduralDisasterModule pm)
            {
                maxCoverage = MathF.Max(maxCoverage, pm.Profile.CoverageRatio);
                float dmgSum = pm.Profile.FireHeat + pm.Profile.ToxicBio + pm.Profile.KineticShock
                             + pm.Profile.ThermalExtreme + pm.Profile.EmpDisrupt + pm.Profile.BioMutation;
                maxDamageWeightSum = MathF.Max(maxDamageWeightSum, dmgSum);
            }
            else
            {
                // 经典灾难（战争/外星/丧尸/瘟疫/火灾）：默认中等覆盖 0.62，若已按烈度预设施加真实物理强化则按实测覆幅与伤害和评估
                float classicCov = MathF.Max(0.62f, disasters[i].EstimatedCoveragePercent / 100f);
                float classicDmg = MathF.Max(1.8f, disasters[i].SeverityWeightSum);
                maxCoverage = MathF.Max(maxCoverage, classicCov);
                maxDamageWeightSum = MathF.Max(maxDamageWeightSum, classicDmg);
            }
        }

        // Ⅳ 级 · 灭世天灾：支持「极高覆幅双灾复合」或「覆幅 >= 86% + 强次生多维杀伤的灭世级超级单灾」（保留主题纯净度！）
        if (isCompound && (maxCoverage > 0.85f || (maxCoverage >= 0.78f && maxDamageWeightSum >= 2.6f)))
            return CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier4_Apocalypse);
        if (!isCompound && maxCoverage >= 0.86f && maxDamageWeightSum >= 2.75f)
            return CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier4_Apocalypse);

        // Ⅲ 级 · 灭城危局：双灾复合、或单灾大覆幅（> 75%）、或高烈度强次生超级单灾（>= 72% 且多维伤害 >= 2.5）
        if (isCompound || maxCoverage > 0.75f || (maxCoverage >= 0.72f && maxDamageWeightSum >= 2.5f))
            return CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier3_CityExtinction);

        if (maxCoverage >= 0.55f || maxDamageWeightSum >= 2.2f)
            return CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier2_RegionalCrisis);

        return CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier1_LocalAnomaly);
    }
}

/// <summary>
/// AI 自主决策的行走目标模式（彻底打破固定地标束缚，支持找特定人物、自由坐标、地标、避险与驻守）
/// </summary>
public enum MoveMode : byte
{
    None = 0,
    GotoNpc = 1,       // 主动去找指定 NPC（如找医生/工程师/盟友面对面商量合作）
    GotoPoint = 2,     // 自主推算并前往地图上任意 (X, Z) 坐标
    GotoLandmark = 3,  // 前往城市地标（hospital / library / supermarket / north_camp / south_gate / center）
    PatrolCrowd = 4,   // 巡游人群聚集区观察或号召
    Hold = 5,          // 原地驻守、加固或研判
    Evade = 6          // 自主规避当前危险方位
}

/// <summary>
/// AI 自主选择的行走路线风格
/// </summary>
public enum RouteStyle : byte
{
    RoadOrderly = 0,     // 稳妥沿城市人行道与道路行走
    ShortcutOffroad = 1, // 抄近道直接穿越空地/公园/街区切往目标（自动绕开建筑）
    DetourSafe = 2       // 主动选择低火势/低危险路段安全绕行
}

/// <summary>
/// 由 NPC 自己的大模型完全自主分析规划出的行走与路线决策
/// </summary>
public sealed class AutonomousMovePlan
{
    public MoveMode Mode { get; init; } = MoveMode.None;
    public int? TargetNpcId { get; init; }
    public float? TargetX { get; init; }
    public float? TargetZ { get; init; }
    public string Landmark { get; init; } = string.Empty;
    public RouteStyle Style { get; init; } = RouteStyle.RoadOrderly;
    public string Reason { get; init; } = string.Empty;

    public string DescribeShort(IReadOnlyList<NPCAgent>? agents = null)
    {
        string styleTag = Style switch
        {
            RouteStyle.ShortcutOffroad => "抄近道",
            RouteStyle.DetourSafe      => "安全绕行",
            _                          => "循路"
        };

        return Mode switch
        {
            MoveMode.GotoNpc when TargetNpcId is int tid && agents != null && tid >= 0 && tid < agents.Count
                => $"寻访 {agents[tid].Occupation}{agents[tid].Name} ({styleTag})",
            MoveMode.GotoPoint when TargetX.HasValue && TargetZ.HasValue
                => $"自由前往 ({TargetX.Value:F0},{TargetZ.Value:F0}) ({styleTag})",
            MoveMode.GotoLandmark when !string.IsNullOrWhiteSpace(Landmark)
                => $"前往 {FormatLandmarkName(Landmark)} ({styleTag})",
            MoveMode.PatrolCrowd => $"巡游人群区 ({styleTag})",
            MoveMode.Hold        => "原地驻守观察",
            MoveMode.Evade       => $"自主避险撤离 ({styleTag})",
            _                    => "自由巡游"
        };
    }

    public static string FormatLandmarkName(string landmark) => landmark.ToLowerInvariant() switch
    {
        "north_camp"   => "北山避难高地",
        "helipad"      => "城郊应急停机坪",
        "library"      => "城市资料馆",
        "hospital"       => "西区医院",
        "pharmacy"       => "社区药店",
        "drugstore"      => "社区药店",
        "workshop"       => "五金工坊",
        "garage"         => "五金工坊",
        "power_station"  => "变电预警塔",
        "power"          => "变电预警塔",
        "tower"          => "变电预警塔",
        "radar_station"  => "海岸观潮雷达哨",
        "radar"          => "海岸观潮雷达哨",
        "coast_station"  => "海岸观潮雷达哨",
        "supermarket"    => "东区超市",
        "south_gate"   => "南城入口",
        "center"       => "中心广场",
        "east_suburb"  => "东郊乡道",
        "west_suburb"  => "西郊乡道",
        _              => landmark
    };
}

/// <summary>
/// NPC 在思考时主动提交的「尝试化解灾难」行动指令
/// </summary>
public sealed record CrisisAttemptOrder(
    string Approach,
    int? PartnerNpcId,
    string? SharedClue);

/// <summary>
/// 本局随机生成的单步隐藏危机化解难题（攻克前对 NPC 与观察者均保密）
/// </summary>
public sealed class CrisisStep
{
    public int StepIndex { get; init; }
    public string GoalTitle { get; init; } = string.Empty;
    public string SecretMethodSummary { get; init; } = string.Empty;
    public string SuggestedProfessions { get; init; } = string.Empty;
    public string VenueHint { get; init; } = "any";
    public bool RequiresCollaboration { get; init; }
    public bool RequiresToolOrResearch { get; init; }
    public bool RequiresDiplomacy { get; init; }
    public string UnlockClueOnComplete { get; init; } = string.Empty;

    public int ProgressPercent { get; set; }
    public bool IsSolved { get; set; }
    public string SolvedBySummary { get; set; } = string.Empty;
    public float SolvedAtSimHour { get; set; }
    /// <summary>
    /// 本步骤上一次产生有效物理进展的模拟时刻、贡献者 ID 及所有参与过有效推进的不同同伴集合（用于真实物理验证冷却与跨人接力）
    /// </summary>
    public float LastProgressSimHour { get; set; } = -99f;
    public int LastContributorNpcId { get; set; } = -1;
    public HashSet<int> ContributorNpcIds { get; } = new();

    /// <summary>
    /// 全城障碍会诊共享状态：连续受挫 >= 2 次时触发全城会诊通报并冻结单人盲目暴力试错，
    /// 必须先造出对症实体装备、推举 KOL 统筹或驾车找核心专家现场汇合后再出手！
    /// </summary>
    public int ConsecutiveFailureCount { get; set; }
    public string LastBottleneckFeedback { get; set; } = string.Empty;
    public bool BottleneckMeetingAnnounced { get; set; }
    public int LastFailureCityToolsSnapshot { get; set; }
    public int LastFailureQualifiedKolsSnapshot { get; set; }
}

/// <summary>
/// 单条初始碎片线索（开局时随机秘密分发给不同专业/身份的 NPC，无人知晓全貌；高烈度灾难含少量待证伪噪点观察）
/// </summary>
public sealed record InitialCrisisClue(
    string PreferredOccupationKeyword,
    string ClueText,
    bool IsNoise = false);

/// <summary>
/// NPC 尝试破解危机难题的历史日志条目
/// </summary>
public sealed record CrisisAttemptRecord(
    float SimHour,
    int NpcId,
    string NpcLabel,
    int StepIndex,
    string Approach,
    bool Advanced,
    bool StepCompleted,
    int NewProgressPercent,
    string Feedback);

/// <summary>
/// 本地大模型/客观裁决器对某次危机破解尝试的评估结果
/// </summary>
public sealed record CrisisEvaluationResult(
    bool Advanced,
    bool StepCompleted,
    int ProgressDelta,
    string Feedback,
    string? UnlockedClue,
    int? MatchedStepIndex = null);

/// <summary>
/// 本局动态随机生成的「灾前化解危机完整蓝图」：
/// - 每局不同（绝不写死固定套路），由本地大模型根据本局灾难与 50 人职业构成动态生成；
/// - 局中对全城 NPC 与观察者全程保密，仅通过碎片线索交流与自主摸索逐步揭晓；
/// - 若在灾难爆发前完成全部步骤，灾难彻底避免（DisasterAvertedVictory）；若猜忌内斗未解开，灾难照常降临。
/// </summary>
public sealed class CrisisSolutionPlan
{
    public string Title { get; init; } = string.Empty;
    public string SecretRootCause { get; init; } = string.Empty;
    public string DisasterType { get; init; } = string.Empty;
    public bool GeneratedByLlm { get; init; }
    public CrisisComplexityTier ComplexityTier { get; set; } = CrisisComplexityTier.Tier1_LocalAnomaly;
    public CrisisDifficultySpec DifficultySpec { get; set; } = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier1_LocalAnomaly);
    public List<CrisisStep> Steps { get; init; } = new(6);
    public List<InitialCrisisClue> InitialClues { get; init; } = new(18);

    /// <summary>
    /// 通过 NPC 公开喊话、面对面碰头或阶段突破已经浮出水面的线索池（按烈度档位动态扩容 10~18 条）
    /// </summary>
    public List<string> DiscoveredClues { get; } = new(18);
    /// <summary>
    /// 第二期「暗流」：追踪内奸投放的假线索，支持被裁判识破或内奸被驱逐后立即标记 [已证伪] 并降权！
    /// </summary>
    public List<PoisonedClueRecord> PoisonedClues { get; } = new(8);
    /// <summary>
    /// 当前有效公开线索数（自动排除已标记 [已证伪] 的内奸假线索，避免拿废线索凑门槛或空转）
    /// </summary>
    public int ValidPublicClueCount
    {
        get
        {
            int cnt = 0;
            for (int i = 0; i < DiscoveredClues.Count; i++)
                if (!DiscoveredClues[i].StartsWith("[已证伪]", StringComparison.Ordinal))
                    cnt++;
            return cnt;
        }
    }
    public List<CrisisAttemptRecord> AttemptHistory { get; } = new(32);
    /// <summary>
    /// 按步骤记录已被采纳的历史方案文本（用于跨步骤去重防复读，杜绝“步1核对图纸”通吃步4~6）
    /// </summary>
    public Dictionary<int, List<string>> AcceptedApproachesByStep { get; } = new();

    public void RecordAcceptedStepApproach(int stepIndex, string? approach)
    {
        if (string.IsNullOrWhiteSpace(approach)) return;
        string trimmed = approach.Trim();
        if (trimmed.Length < 6) return;
        if (!AcceptedApproachesByStep.TryGetValue(stepIndex, out var list))
        {
            list = new List<string>(6);
            AcceptedApproachesByStep[stepIndex] = list;
        }
        if (list.Count < 8)
            list.Add(trimmed);
    }

    /// <summary>
    /// 检测提交方案是否高度复读了某前序步骤（非当前目标步）已采纳的话术（防止万能套话跨步通吃）
    /// </summary>
    public bool IsCrossStepRepeatedApproach(int targetStepIndex, string? approach, out int matchedPrevStep)
    {
        matchedPrevStep = -1;
        string trimmed = (approach ?? string.Empty).Trim();
        if (trimmed.Length < 8) return false;

        foreach (var kv in AcceptedApproachesByStep)
        {
            if (kv.Key == targetStepIndex || kv.Key > targetStepIndex) continue;
            var prevList = kv.Value;
            for (int i = 0; i < prevList.Count; i++)
            {
                if (ComputeBigramJaccard(trimmed, prevList[i]) >= 0.56)
                {
                    matchedPrevStep = kv.Key;
                    return true;
                }
            }
        }
        return false;
    }

    // 最终执行步骤的真实物理部署摩擦状态（方案通过后不再 0 秒瞬间获胜，需经历真实物理部署耗时）
    public bool FinalDeploymentActive { get; set; }
    public float FinalDeploymentRequiredHours { get; set; }
    public float FinalDeploymentElapsedHours { get; set; }
    public string FinalDeploymentLeadSummary { get; set; } = string.Empty;
    public bool IsPartialMitigationApplied { get; set; }
    public float AppliedMitigationPercent { get; set; }

    public int SolvedStepCount => Steps.Count(s => s.IsSolved);
    public int TotalStepCount => Steps.Count;
    public bool IsFullySolved => Steps.Count > 0 && Steps.All(s => s.IsSolved);
    public float FinalDeploymentProgressRatio =>
        FinalDeploymentRequiredHours > 0.01f
            ? Math.Clamp(FinalDeploymentElapsedHours / FinalDeploymentRequiredHours, 0f, 1f)
            : 0f;

    /// <summary>
    /// 灾前未能在倒计时归零前彻底完工时，按全部步骤（兼容 3~6 步动态烈度）的连续综合完成度计算减灾削弱比例（0.0 ~ 0.55）。
    /// 对应灾难持续强度倍率 HazardIntensityScale = clamp(1 - mitigation, 0.45, 1.0)，最低保留 45% 原始灾害强度！
    /// </summary>
    public float ComputePreIgniteMitigationRatio()
    {
        if (Steps.Count == 0 || IsFullySolved) return 0f;
        float stepScore = 0f;
        for (int i = 0; i < Steps.Count; i++)
        {
            if (Steps[i].IsSolved) stepScore += 1.0f;
            else stepScore += Math.Clamp(Steps[i].ProgressPercent / 100f, 0f, 1f) * 0.75f;
        }
        float overallProgress = Math.Clamp(stepScore / Steps.Count, 0f, 1f);
        if (FinalDeploymentActive)
            overallProgress = MathF.Min(1f, overallProgress + FinalDeploymentProgressRatio * 0.20f);
        return Math.Clamp(overallProgress * 0.55f, 0f, 0.55f);
    }

    /// <summary>
    /// 计算当前综合破解完成度 [0.0, 1.0]（供 T-6.5h 停机坪动态预警与 UI 进度统计复用，兼容 3~6 步）
    /// </summary>
    public float ComputeOverallProgressRatio()
    {
        if (Steps.Count == 0) return 0f;
        float sum = 0f;
        for (int i = 0; i < Steps.Count; i++)
            sum += Steps[i].IsSolved ? 1.0f : Math.Clamp(Steps[i].ProgressPercent / 100f, 0f, 1f);
        return Math.Clamp(sum / Steps.Count, 0f, 1f);
    }

    public CrisisStep? GetCurrentActiveStep()
    {
        for (int i = 0; i < Steps.Count; i++)
            if (!Steps[i].IsSolved) return Steps[i];
        return null;
    }

    public CrisisStep? GetFinalExecutionStep() => Steps.Count > 0 ? Steps[^1] : null;

    /// <summary>
    /// 返回当前逻辑上允许推进的所有未解步骤（适配 3~6 步动态规模 + 严格步骤顺序锁，彻底禁止跳步抢跑）：
    /// - 第 1 步未完成前始终开放；
    /// - 第 N+1 步（非最终步）必须等第 N 步达到 ProgressPercent >= 80 或已攻克后才解锁开放；
    /// - 最终汇总执行步（最后一步）必须等全部前序步骤（1 ~ N-1）均已攻克（IsSolved == true）后才开放；
    /// - 若最终步已进入真实物理部署倒计时（FinalDeploymentActive == true），不再开放新方案评审（等待部署完工）。
    /// </summary>
    public List<CrisisStep> GetEvaluableSteps()
    {
        var result = new List<CrisisStep>(Steps.Count);
        if (Steps.Count == 0 || IsFullySolved || FinalDeploymentActive) return result;

        int finalPos = Steps.Count - 1;
        bool allPrereqSolved = true;

        for (int i = 0; i < finalPos; i++)
        {
            var s = Steps[i];
            if (!s.IsSolved) allPrereqSolved = false;

            // 严格顺序锁：前一步未达到 80%（或未完成）时，严禁提前解锁第 i+1 步！
            bool prevUnlocked = i == 0 || Steps[i - 1].IsSolved || Steps[i - 1].ProgressPercent >= 80;
            if (!prevUnlocked) break;

            if (!s.IsSolved)
                result.Add(s);
        }

        // 仅当全部前序步骤均已攻克，才开放最终全城执行步骤
        var finalStep = Steps[finalPos];
        if (!finalStep.IsSolved && allPrereqSolved)
            result.Add(finalStep);

        return result;
    }

    /// <summary>
    /// 计算第 stepIndex 步推进超过 40% 所需的全城已公开有效线索最低数量（按烈度档位与步骤索引递增）：
    /// - Ⅰ/Ⅱ 级：步1需2条，后续每步 +1；
    /// - Ⅲ/Ⅳ 级：步1需3条，后续每步 +1；
    /// - 自动封顶于本局真实有效初始线索总数与 MaxPublicClues，确保物理上 100% 可达成；
    /// - 若蓝图未配置任何初始线索（极简单测手工构造），返回 0 不额外设障。
    /// </summary>
    public int GetRequiredPublicCluesForStep(int stepIndex)
    {
        if (InitialClues.Count == 0) return 0;
        int trueInitialClues = 0;
        for (int i = 0; i < InitialClues.Count; i++)
            if (!InitialClues[i].IsNoise)
                trueInitialClues++;
        if (trueInitialClues <= 0) return 0;

        int baseReq = DifficultySpec.Tier >= CrisisComplexityTier.Tier3_CityExtinction ? 3 : 2;
        int rawReq = baseReq + Math.Max(0, stepIndex - 1);
        int cap = Math.Min(trueInitialClues, Math.Max(2, DifficultySpec.MaxPublicClues));
        return Math.Clamp(rawReq, 1, cap);
    }

    /// <summary>
    /// 确保蓝图严格匹配本局灾难物理烈度档位（补齐 3~6 步与 8~18 条线索，高烈度自动掺入少量现实感待证伪噪点观察）
    /// </summary>
    public void EnsureSpecCompliance(CrisisDifficultySpec spec, IReadOnlyList<NPCAgent> agents, int seed)
    {
        ComplexityTier = spec.Tier;
        DifficultySpec = spec;

        var rng = new Random(seed ^ 0x51A7B9);
        bool isKaijuDisaster = IsKaijuDisaster(DisasterType);
        bool isWaterDisaster = IsWaterFloodDisaster(DisasterType);
        bool isBioDisaster = IsBioToxicDisaster(DisasterType);
        bool isWarOrAlien = DisasterType.Contains("战", StringComparison.Ordinal) || DisasterType.Contains("外星", StringComparison.Ordinal);

        // 怪兽入侵专属强制 6 步完整驱离蓝图，绝不回退燃气/防火模板
        int targetStepCount = isKaijuDisaster ? 6 : spec.StepCount;

        string[] extraStepTemplates = isKaijuDisaster
            ? new[]
            {
                "声呐/地脉异常定位|前往南门与东郊海岸核查声呐与地脉震动波形，锁定巨兽逼近方位|工程师、消防员|south_gate",
                "生物弱点频率破译|在资料馆比对低频生物共振谱，破译可扰乱巨兽神经节律的频段|医生、工程师|library",
                "KOL 疏散与防线动员|由社区代表协同各派系组织外围民众避险并划定驱离防线|业委会主任、协调代表|center",
                "研制实体次声波/电磁驱离装备|在医院与西郊工坊赶制次声波发射器或高功率电磁干扰件|工程师、汽修师傅|west_suburb",
                "海岸/山脚前沿布设供能|在东郊海岸或北山脚下完成驱离阵列布设与应急电源并网|工程师、交警|east_suburb"
            }
            : isWaterDisaster
            ? new[]
            {
                "复核次生倒灌口与潮位监测|由相关人员核查低洼排水口与沿河堤岸薄弱段水位，排查暗涌渗漏路径|工程师、救援队长|south_gate",
                "装配应急防水围堰与抽排水组件|结合已锁定倒灌口制作沙袋围堰、止水气囊与移动排水泵组件|汽修师傅、工兵|east_suburb",
                "统筹跨街区封闸导流与高地疏散|联合社区代表协调各片区同步启用蓄滞洪带并打通北山撤离通道|业委会主任、协调代表|north_camp"
            }
            : isBioDisaster
                ? new[]
                {
                    "交叉核验冷链与通风二次污染源|核查医院与物流仓库周边采样读数，排除错误传染假说|药剂师、护士|west_suburb",
                    "制备批量抑菌中和喷剂与过滤件|结合样本机理制备可供多点消杀与个人防护的耗材|药剂师、汽修师傅|hospital",
                    "统筹全城分区隔离与消杀投放共识|联合社区代表统一安排物资分发与防护隔离点分工|业委会主任、协调代表|supermarket"
                }
                : isWarOrAlien
                    ? new[]
                    {
                        "核验中继频段与误判坐标信源|排查城区无线电与雷达干扰源，确认真实发射窗口|工程师、记者|library",
                        "组装民用中立识别应答发射组件|制备高功率识别信标与备用电源确保信号持续广播|工程师、汽修师傅|east_suburb",
                        "促成跨派系静默克制与联名协议|联合社区与各方代表停止内耗，统一发送和平确认电文|协调代表、社区书记|north_camp"
                    }
                    : new[]
                    {
                        "交叉核验次生源头与异常读数|由相关人员核对第二受灾方位与监测站异常读数，排除错误假说|工程师、技术员|west_suburb",
                        "研制针对性物理缓冲/中和耗材|结合已查明的物理机理，制备足量可供全城多点投放的防护元件|药剂师、工程师|supermarket",
                        "打通多点协同调度与防线共识|联合社区代表与各派协调人确认多点同步执行分工，消除猜忌|业委会主任、协调代表|south_gate"
                    };

        // 若 LLM 生成的步骤少于本档位要求（或怪兽局专属 6 步），在最终执行步之前自然插入独立调查/制备维度
        while (Steps.Count < targetStepCount)
        {
            var tpl = extraStepTemplates[(Steps.Count - 1 + rng.Next(extraStepTemplates.Length)) % extraStepTemplates.Length].Split('|');
            int insertPos = Math.Max(0, Steps.Count - 1); // 插在最终执行步之前
            Steps.Insert(insertPos, new CrisisStep
            {
                StepIndex = insertPos + 1,
                GoalTitle = tpl[0],
                SecretMethodSummary = tpl[1],
                SuggestedProfessions = tpl[2],
                VenueHint = tpl[3],
                RequiresCollaboration = true,
                RequiresToolOrResearch = tpl[0].Contains("研制"),
                RequiresDiplomacy = tpl[0].Contains("共识"),
                UnlockClueOnComplete = $"核实确认【{tpl[0]}】物理参数达标，可汇入最终全城阻断部署"
            });
        }

        // 若超出档位上限则裁剪中间冗余步并保持最后一步为终局执行步
        while (Steps.Count > targetStepCount && Steps.Count > 3)
            Steps.RemoveAt(Steps.Count - 2);

        // 重排连续 StepIndex (1..N)
        for (int i = 0; i < Steps.Count; i++)
        {
            var s = Steps[i];
            if (s.StepIndex != i + 1)
            {
                var reindexed = new CrisisStep
                {
                    StepIndex = i + 1,
                    GoalTitle = s.GoalTitle,
                    SecretMethodSummary = s.SecretMethodSummary,
                    SuggestedProfessions = s.SuggestedProfessions,
                    VenueHint = s.VenueHint,
                    RequiresCollaboration = s.RequiresCollaboration,
                    RequiresToolOrResearch = s.RequiresToolOrResearch,
                    RequiresDiplomacy = s.RequiresDiplomacy,
                    UnlockClueOnComplete = s.UnlockClueOnComplete,
                    ProgressPercent = s.ProgressPercent,
                    IsSolved = s.IsSolved,
                    SolvedBySummary = s.SolvedBySummary,
                    SolvedAtSimHour = s.SolvedAtSimHour,
                    LastProgressSimHour = s.LastProgressSimHour,
                    LastContributorNpcId = s.LastContributorNpcId
                };
                foreach (int cid in s.ContributorNpcIds) reindexed.ContributorNpcIds.Add(cid);
                Steps[i] = reindexed;
            }
        }

        // 1. 校验并对齐所有初始线索的职业关键词：确保每条线索的 jobKeyword 都能真实命中当前城镇里的在场居民职业！
        var residentJobs = agents
            .Select(a => a.Occupation)
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Distinct()
            .ToList();
        string PickResidentJobKeyword(int slotIdx)
        {
            if (residentJobs.Count == 0) return "市民";
            string job = residentJobs[slotIdx % residentJobs.Count];
            return job.Length >= 2 ? job[..2] : job;
        }
        bool MatchesAnyResident(string kw) =>
            !string.IsNullOrWhiteSpace(kw) && residentJobs.Any(j => j.Contains(kw, StringComparison.Ordinal));

        for (int cIdx = 0; cIdx < InitialClues.Count; cIdx++)
        {
            var cl = InitialClues[cIdx];
            if (!MatchesAnyResident(cl.PreferredOccupationKeyword))
            {
                InitialClues[cIdx] = cl with { PreferredOccupationKeyword = PickResidentJobKeyword(cIdx + rng.Next(Math.Max(1, residentJobs.Count))) };
            }
        }

        // 2. 补齐有效线索：仅描述零散异常现象、监测读数与潜在材料位置，且职业关键词严格从本局真实居民中抽取，严禁剧透解法！
        string[] symptomTemplates =
        {
            "传感器异常记录：与【{0}】相关的区域检测到反常波动，亟需多方比对源头数据",
            "一线目击碎片：涉【{0}】方向出现未明异象，单凭现有观察尚无法确认完整机理",
            "值守档案线索：旧监测台留有与【{0}】有关的异常曲线，需专业同伴交叉核验",
            "现场遗留征兆：周边设施在【{0}】环节暴露脆弱点，需进一步排查具体物理条件"
        };
        int targetTrueClues = Math.Max(3, spec.InitialClueCount - spec.NoiseClueCount);
        int stepCursor = 0;
        int guard = 0;
        while (InitialClues.Count(c => !c.IsNoise) < targetTrueClues && Steps.Count > 0 && guard++ < 48)
        {
            var st = Steps[stepCursor % Steps.Count];
            string tpl = symptomTemplates[(stepCursor / Steps.Count) % symptomTemplates.Length];
            stepCursor++;
            string clueText = string.Format(tpl, st.GoalTitle);
            if (clueText.Length > 52) clueText = clueText[..52];
            if (!InitialClues.Any(c => string.Equals(c.ClueText, clueText, StringComparison.Ordinal)))
            {
                string kw = PickResidentJobKeyword(InitialClues.Count + rng.Next(Math.Max(1, residentJobs.Count)));
                InitialClues.Add(new InitialCrisisClue(kw, clueText, IsNoise: false));
            }
        }

        // 3. 按烈度与灾种类别补足现实感待证伪噪点观察（海啸/水灾绝不混入燃气泄漏噪声！）
        string[] noisePool = isWaterDisaster
            ? new[]
            {
                "未核实传闻：有路人怀疑只是低洼路段雨水箅堵塞积水，未必与大潮倒灌有关",
                "局部错觉观察：东郊泵站短暂启停后水位略降，有人误以为潮峰已自行退去",
                "未经交叉印证的目击：南岸堤脚渗出浑水，但暂无法确认是否与主倒灌口连通",
                "过时检测读数：清晨旧水位标尺一度卡顿归零，有人据此以为海啸预警是误报"
            }
            : new[]
            {
                "未核实传闻：有路人怀疑只是老城区局部线路老化或传感器漂移，未必是全局异象",
                "局部错觉观察：东郊变电站跳闸时曾出现短暂闪烁，有人猜测单靠断电就能完全停住灾变",
                "未经交叉印证的目击：南城口水井出现浑浊，但暂无法确认是否与本次核心异常同源",
                "过时检测读数：清晨旧气象站传感器一度报错归零，有人据此以为异象已自行消退"
            };
        int noiseAdded = InitialClues.Count(c => c.IsNoise);
        int noiseOffset = rng.Next(noisePool.Length);
        for (int n = 0; n < noisePool.Length && noiseAdded < spec.NoiseClueCount && InitialClues.Count < spec.InitialClueCount; n++)
        {
            string nTxt = noisePool[(n + noiseOffset) % noisePool.Length];
            if (!InitialClues.Any(c => string.Equals(c.ClueText, nTxt, StringComparison.Ordinal)))
            {
                string kw = PickResidentJobKeyword(n * 3 + 1);
                InitialClues.Add(new InitialCrisisClue(kw, nTxt, IsNoise: true));
                noiseAdded++;
            }
        }
    }

    /// <summary>
    /// 卫生校验：拦截裁判元评语（如“actor未利用”“当前步骤最佳切入点”）与纯日常生存独白污染公共危机线索池
    /// </summary>
    public static bool IsCleanCrisisClue(string? clue)
    {
        if (string.IsNullOrWhiteSpace(clue)) return false;
        string t = clue.Trim();
        if (t.Length < 6) return false;

        // 1. 严禁任何裁判内部点评/元信息泄漏进公共线索池
        string[] metaLeakTokens =
        {
            "actor", "Actor", "未利用", "切入点", "当前步骤", "本步骤", "已知线索中",
            "progressDelta", "stepCompleted", "matchedStep", "裁判", "评估结果",
            "未切中", "偏离步骤", "缺关键职业", "需跨专业", "第1步", "第2步", "第3步"
        };
        for (int i = 0; i < metaLeakTokens.Length; i++)
            if (t.Contains(metaLeakTokens[i], StringComparison.OrdinalIgnoreCase))
                return false;

        // 2. 拦截不含任何危机机理/线索特征的纯日常生存流水账（例如“急救站张国强有粮，三人同行走西路”）
        string[] survivalChatterTokens =
        {
            "有粮", "分粮", "抢粮", "抢盐", "囤粮", "缺粮", "三人同行", "结伴走",
            "跟我走", "走西路", "走北路", "去北山", "进掩体", "躲掩体", "防空洞有位置",
            "发口罩", "换口罩", "带三天存粮", "先保命", "快撤离"
        };
        string[] crisisDomainTokens =
        {
            "频", "MHz", "Hz", "信号", "载波", "干扰", "电台", "基站", "雷达", "管网",
            "样本", "毒", "孢子", "纳米", "病原", "抗体", "药剂", "中和", "化学", "抑菌",
            "金属离子", "盐水", "失活", "源头", "泄漏", "故障", "阀", "机房", "残骸",
            "停火", "谈判", "外交", "加密", "密码", "热力", "裂隙", "地热", "磁场", "异常",
            "特征", "机理", "阻断", "铁门", "灼蚀", "核心", "装置", "传感器", "实验室"
        };

        bool looksLikeChatter = false;
        for (int i = 0; i < survivalChatterTokens.Length; i++)
            if (t.Contains(survivalChatterTokens[i], StringComparison.Ordinal))
            {
                looksLikeChatter = true;
                break;
            }

        if (looksLikeChatter)
        {
            bool hasDomainFact = false;
            for (int i = 0; i < crisisDomainTokens.Length; i++)
                if (t.Contains(crisisDomainTokens[i], StringComparison.OrdinalIgnoreCase))
                {
                    hasDomainFact = true;
                    break;
                }
            if (!hasDomainFact) return false;
        }

        return true;
    }

    /// <summary>
    /// 拦截纯日常求生动作误入灾前危机裁判（避免把“进掩体/分粮/发口罩/带人撤离”当成解谜提交既污染日志又白烧 LLM 耗时）
    /// </summary>
    public static bool IsPlausibleCrisisAttempt(string? approach, ActionType? chosenAction = null)
    {
        if (string.IsNullOrWhiteSpace(approach)) return false;
        string t = approach.Trim();
        if (t.Length < 4) return false;

        // 只要包含明确针对灾难根源/机理/装置/溯源/中和/干扰/破译/外交停火的解谜动作词，即放行给裁判评审
        string[] resolutionIntentTokens =
        {
            "溯源", "排查", "核查", "勘查", "查明", "提取", "分析", "化验", "检测", "实验", "研制",
            "配制", "中和", "阻断", "失活", "干扰", "屏蔽", "破译", "破解", "解码", "调频", "发射",
            "信号", "载波", "频段", "频率", "电台", "基站", "雷达", "管网", "阀门", "泄压", "封堵",
            "拆解", "修复", "改装", "装置", "设备", "核心", "源头", "零号", "样本", "毒株", "药剂",
            "解药", "疫苗", "谈判", "和谈", "停火", "外交", "联名", "协议", "热线", "中立", "信标",
            "信号塔", "残骸", "图纸", "档案", "数据", "机理", "抑制", "消杀", "净化",
            "声呐", "地脉", "次声波", "超声波", "驱离", "弱点", "共振", "阵列", "供能",
            "疏散", "防线", "布设", "电磁", "生物", "巨兽", "怪兽", "并网", "动员",
            "围堰", "导流", "排水", "封闸", "监测", "震波", "频谱", "发射器"
        };
        for (int i = 0; i < resolutionIntentTokens.Length; i++)
            if (t.Contains(resolutionIntentTokens[i], StringComparison.OrdinalIgnoreCase))
                return true;

        // 若完全没有解谜词，且属于典型的纯日常求生/避难/抢粮/发口罩/撤离话语，则直接拦截不送裁判
        string[] pureSurvivalTokens =
        {
            "进掩体", "躲掩体", "建掩体", "建防空洞", "防空洞", "避难", "加固", "存粮", "分粮", "抢粮", "抢盐", "囤粮",
            "找食物", "买粮", "去超市", "去北山", "撤离", "逃离", "跑路", "带人撤", "撤向", "急救站",
            "发口罩", "做口罩", "湿布口罩", "滤毒面具", "包扎", "止血", "互助", "求救", "收留", "入驻"
        };
        for (int i = 0; i < pureSurvivalTokens.Length; i++)
            if (t.Contains(pureSurvivalTokens[i], StringComparison.Ordinal))
                return false;

        // 纯逃跑/抢粮动作且无任何解谜词，拦截
        if (chosenAction is ActionType.LootSupplies or ActionType.FleeDanger)
            return false;

        // 兜底放行：字数 >= 6 且不含纯求生词、非纯逃跑抢粮，交由低温裁判客观判断，绝不因老灾种关键词误杀新怪兽/原创灾
        return t.Length >= 6;
    }

    public bool TryAddPublicClue(string clue)
    {
        if (!IsCleanCrisisClue(clue)) return false;
        string trimmed = clue.Trim();
        if (trimmed.Length > 56) trimmed = trimmed[..56];
        if (DiscoveredClues.Any(c => string.Equals(c, trimmed, StringComparison.Ordinal))) return false;
        DiscoveredClues.Add(trimmed);
        int maxClues = Math.Max(8, DifficultySpec.MaxPublicClues);
        if (DiscoveredClues.Count > maxClues)
            DiscoveredClues.RemoveAt(0);
        return true;
    }

    /// <summary>
    /// 暗流内奸投放假线索：过安全过滤后写入公共线索池并内部登记作者（严禁在展示层暴露作者身份），
    /// 后续一旦被裁判识破矛盾或作者被社区驱逐，立即标记 [已证伪] 并从有效线索降权！
    /// </summary>
    public bool TryAddPoisonedPublicClue(string fakeClue, int authorNpcId, float simHour)
    {
        if (!SaboteurHelper.IsSafeFakeClue(fakeClue)) return false;
        string trimmed = fakeClue.Trim();
        if (trimmed.Length > 50) trimmed = trimmed[..50];
        if (DiscoveredClues.Any(c => c.Contains(trimmed, StringComparison.Ordinal))) return false;

        DiscoveredClues.Add(trimmed);
        int maxClues = Math.Max(8, DifficultySpec.MaxPublicClues);
        if (DiscoveredClues.Count > maxClues)
            DiscoveredClues.RemoveAt(0);

        PoisonedClues.Add(new PoisonedClueRecord
        {
            ClueText = trimmed,
            AuthorNpcId = authorNpcId,
            SimHour = simHour,
            IsDiscredited = false
        });
        return true;
    }

    /// <summary>
    /// 当内奸被社区驱逐时，将其此前投放的假线索立即标注 [已证伪] 并降权移至队首（避免好人继续拿废线索空转）
    /// </summary>
    public int DiscreditPoisonedCluesByAuthor(int authorNpcId)
    {
        int count = 0;
        for (int i = 0; i < PoisonedClues.Count; i++)
        {
            var pc = PoisonedClues[i];
            if (pc.AuthorNpcId == authorNpcId && !pc.IsDiscredited)
            {
                pc.IsDiscredited = true;
                MarkDiscoveredClueDiscredited(pc.ClueText);
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// 当裁判识破方案引用了矛盾假线索时，比对并标注对应的内奸假线索为 [已证伪]
    /// </summary>
    public int DiscreditPoisonedClueMatching(string? approachOrFeedback)
    {
        if (string.IsNullOrWhiteSpace(approachOrFeedback) || PoisonedClues.Count == 0) return 0;
        int count = 0;
        for (int i = 0; i < PoisonedClues.Count; i++)
        {
            var pc = PoisonedClues[i];
            if (pc.IsDiscredited) continue;
            if (ComputeBigramJaccard(approachOrFeedback, pc.ClueText) >= 0.22)
            {
                pc.IsDiscredited = true;
                MarkDiscoveredClueDiscredited(pc.ClueText);
                count++;
            }
        }
        return count;
    }

    private void MarkDiscoveredClueDiscredited(string rawClue)
    {
        for (int i = 0; i < DiscoveredClues.Count; i++)
        {
            if (string.Equals(DiscoveredClues[i], rawClue, StringComparison.Ordinal))
            {
                string tagged = $"[已证伪]{rawClue}";
                DiscoveredClues.RemoveAt(i);
                DiscoveredClues.Insert(0, tagged);
                break;
            }
        }
    }

    /// <summary>
    /// 判断某 NPC 是否属于具备专业研发/勘测/医疗/工程/应急协调背景的岗位（用于在缺特殊装备/专业核验时自然分工，避免非专业市民反复空手碰壁）
    /// </summary>
    public static bool IsSpecialistOccupation(string? occupation)
    {
        if (string.IsNullOrWhiteSpace(occupation)) return false;
        string[] specTokens =
        {
            "医", "药", "疾控", "护士", "工", "电", "通信", "建筑", "结构", "科研", "研究",
            "教授", "物理", "化学", "生物", "技", "修", "警", "消防", "退伍", "救援", "主任", "程序"
        };
        for (int i = 0; i < specTokens.Length; i++)
            if (occupation.Contains(specTokens[i], StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// 判断某一步骤是否物理上必须由具备号召力的正式 KOL 领导团队统一完成（外交协调步或最终全城同步执行步，绝不能靠单打独斗散客各自碰壁完成）
    /// </summary>
    public bool RequiresKolLeadership(CrisisStep step)
    {
        if (step.RequiresDiplomacy) return true;
        return Steps.Count > 0 && step.StepIndex == Steps[^1].StepIndex;
    }

    /// <summary>
    /// 判断某位 NPC 是否具备带队执行 KOL 统领级任务的有效资格（自身是率领 >= minFollowers 名追随者的正式 KOL，或已加入此类达标 KOL 阵营统一行动）
    /// </summary>
    public static bool HasQualifiedKolBacking(NPCAgent actor, IReadOnlyList<NPCAgent>? allAgents, int minFollowers = 2)
    {
        int req = Math.Max(2, minFollowers);
        if (actor.IsKol && actor.FollowerCount >= req) return true;
        if (actor.FollowingKolId is int kid && allAgents != null && kid >= 0 && kid < allAgents.Count)
        {
            var leader = allAgents[kid];
            if (leader.IsAlive && leader.IsKol && leader.FollowerCount >= req)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 统计全城当前存活的达标 KOL 数量（正式 KOL 且已凝聚 >= minFollowers 名追随者）
    /// </summary>
    public static int CountQualifiedKols(IReadOnlyList<NPCAgent> agents, int minFollowers = 2)
    {
        int req = Math.Max(2, minFollowers);
        int cnt = 0;
        for (int i = 0; i < agents.Count; i++)
            if (agents[i].IsAlive && agents[i].IsKol && agents[i].FollowerCount >= req)
                cnt++;
        return cnt;
    }

    /// <summary>
    /// 统计行动者本人及其 28m 内面对面汇合的存活同伴实际携带的实体装备总数（严禁 300 米外隔空空喊借用他人工具！）
    /// </summary>
    public static int CountOnsiteTools(NPCAgent actor, IReadOnlyList<NPCAgent>? allAgents, float radiusMeters = 28f)
    {
        int cnt = actor.EquippedTool != null ? 1 : 0;
        if (allAgents == null) return cnt;
        float r2 = radiusMeters * radiusMeters;
        for (int i = 0; i < allAgents.Count; i++)
        {
            var peer = allAgents[i];
            if (!peer.IsAlive || peer.HasEscapedRegion || peer.Id == actor.Id || peer.EquippedTool == null) continue;
            float dx = peer.X - actor.X;
            float dz = peer.Z - actor.Z;
            if (dx * dx + dz * dz <= r2) cnt++;
        }
        return cnt;
    }

    /// <summary>
    /// 统计现场 28m 内 + 所属 KOL 阵营统一协同部署的实体装备总数（用于重灾最终全城同步执行步校验团队多装备协同）
    /// </summary>
    public static int CountTeamOrOnsiteTools(NPCAgent actor, IReadOnlyList<NPCAgent>? allAgents, float radiusMeters = 28f)
    {
        if (allAgents == null) return actor.EquippedTool != null ? 1 : 0;
        int? teamKolId = actor.IsKol ? actor.Id : actor.FollowingKolId;
        float r2 = radiusMeters * radiusMeters;
        int cnt = 0;
        for (int i = 0; i < allAgents.Count; i++)
        {
            var a = allAgents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.EquippedTool == null) continue;
            if (a.Id == actor.Id)
            {
                cnt++;
                continue;
            }
            bool sameKolTeam = teamKolId.HasValue && (a.Id == teamKolId.Value || a.FollowingKolId == teamKolId.Value);
            float dx = a.X - actor.X;
            float dz = a.Z - actor.Z;
            if (sameKolTeam || dx * dx + dz * dz <= r2)
                cnt++;
        }
        return cnt;
    }

    /// <summary>
    /// 判断某一步骤当前是否正在核验冷却中（当 StepCooldownHours <= 0 时彻底无时间冷却限制，只要换同伴协作即可立即接力）
    /// </summary>
    public float GetRemainingStepCooldownHours(CrisisStep step, float currentSimHour)
    {
        if (step.ProgressPercent <= 0 || step.IsSolved || DifficultySpec.StepCooldownHours <= 0.001f) return 0f;
        return MathF.Max(0f, DifficultySpec.StepCooldownHours - (currentSimHour - step.LastProgressSimHour));
    }

    /// <summary>
    /// 评估某一步骤当前是否正等待特殊实体装备/专业人员/达标 KOL 统一领导（基于全城已公开实测状态，绝不剧透秘密答案）
    /// </summary>
    public bool IsStepBlockedWaitingForAssets(CrisisStep step, int cityToolCount, int qualifiedKolCount, out string waitReason)
    {
        waitReason = string.Empty;
        if (step.IsSolved) return false;

        bool isFinal = Steps.Count > 0 && step.StepIndex == Steps[^1].StepIndex;
        bool needsKol = RequiresKolLeadership(step);

        int reqKolFollowers = Math.Max(2, DifficultySpec.RequiredKolFollowers);
        int reqFinalTools = Math.Max(1, DifficultySpec.RequiredFinalTools);
        // 1. 需 KOL 统一领导的步骤（外交协调 / 最终全城同步执行）：若尚无达标 KOL(率>=reqKolFollowers追随者)，理论推进满 50% 后必须等待推举领袖统一带队！
        if (needsKol && step.ProgressPercent >= 50 && qualifiedKolCount == 0)
        {
            waitReason = $"阶段{step.StepIndex}须由正式KOL(率>={reqKolFollowers}名追随者)统一领导全城完成，单打独斗无法突破(当前0达标KOL)：请先发起倡议(becomeKol)或响应/推举领袖(followKolId/endorseNpcId)凝聚队伍！";
            return true;
        }

        // 2. 引擎级硬瓶颈：需要工具或最终执行步且已达 50%+，全城实体装备数量不足
        int minCityTools = isFinal ? reqFinalTools : 1;
        if (step.ProgressPercent >= 50 && (step.RequiresToolOrResearch || isFinal) && cityToolCount < minCityTools)
        {
            waitReason = $"阶段{step.StepIndex}卡在{step.ProgressPercent}%等待实体对症工具/设备(当前全城{cityToolCount}件，需>={minCityTools}件，请专业人员先craftTool造物，他人勿重复碰壁)";
            return true;
        }

        // 3. 公开实测受挫瓶颈：该步进度已 >= 50% 且最近已有至少 2 次公开失败明确反馈缺工具/采样/监测设备，全城仍 0 工具
        if (step.ProgressPercent >= 50 && cityToolCount == 0)
        {
            int toolLackHits = 0;
            for (int i = 0; i < AttemptHistory.Count && i < 12; i++)
            {
                var r = AttemptHistory[i];
                if (r.StepIndex == step.StepIndex && !r.Advanced
                    && (r.Feedback.Contains("工具", StringComparison.Ordinal)
                        || r.Feedback.Contains("设备", StringComparison.Ordinal)
                        || r.Feedback.Contains("采样", StringComparison.Ordinal)
                        || r.Feedback.Contains("监测", StringComparison.Ordinal)
                        || r.Feedback.Contains("阻断剂", StringComparison.Ordinal)))
                {
                    toolLackHits++;
                }
            }
            if (toolLackHits >= 2)
            {
                waitReason = $"阶段{step.StepIndex}已实测卡在{step.ProgressPercent}%：急需专业人员先自制监测/采样/阻断装备(craftTool)，装备未就位前请勿盲目碰壁";
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 判断指定 NPC 当前是否适合尝试提交 crisisAction（若所有可推进步都在冷却，或等待达标 KOL 统一领导/特殊装备而本市民不具备资格，则拦截无意义碰壁）
    /// </summary>
    public bool ShouldSkipRedundantAttempt(
        NPCAgent actor,
        float currentSimHour,
        int cityToolCount,
        int qualifiedKolCount,
        out string skipReason,
        IReadOnlyList<NPCAgent>? allAgents = null)
    {
        skipReason = string.Empty;
        // 1. 若最终物理部署已启动，拦截多余重评
        if (FinalDeploymentActive)
        {
            skipReason = $"最终物理部署进行中({FinalDeploymentElapsedHours:F1}h/{FinalDeploymentRequiredHours:F1}h)，携装备持续协作即可加速完工";
            return true;
        }

        var evalSteps = GetEvaluableSteps();
        if (evalSteps.Count == 0)
        {
            skipReason = "当前无可推进阶段";
            return true;
        }

        int reqKolFollowers = Math.Max(2, DifficultySpec.RequiredKolFollowers);
        int reqFinalTools = Math.Max(1, DifficultySpec.RequiredFinalTools);
        bool actorHasTool = actor.EquippedTool != null;
        int onsiteTools = CountOnsiteTools(actor, allAgents, radiusMeters: 28f);
        int teamOrOnsiteTools = CountTeamOrOnsiteTools(actor, allAgents, radiusMeters: 28f);
        bool actorIsSpec = IsSpecialistOccupation(actor.Occupation);
        bool actorHasKolTeam = HasQualifiedKolBacking(actor, allAgents, reqKolFollowers);
        int effectiveQualifiedKols = allAgents != null ? CountQualifiedKols(allAgents, reqKolFollowers) : qualifiedKolCount;

        int coolingCount = 0;
        int actionableCount = 0;
        string sampleReason = string.Empty;

        for (int i = 0; i < evalSteps.Count; i++)
        {
            var s = evalSteps[i];
            bool isFinal = Steps.Count > 0 && s.StepIndex == Steps[^1].StepIndex;
            float remCool = GetRemainingStepCooldownHours(s, currentSimHour);
            if (remCool > 0.05f)
            {
                coolingCount++;
                if (string.IsNullOrEmpty(sampleReason))
                    sampleReason = $"阶段{s.StepIndex}现场核验冷却中(余{remCool:F1}h)";
                continue;
            }

            // 线索发掘前置门槛：已达 40% 但全城有效公开线索（排除 [已证伪]）尚不足，先去街头汇合/shareClue 汇总情报再推进！
            int reqCluesForStep = GetRequiredPublicCluesForStep(s.StepIndex);
            if (reqCluesForStep > 0 && s.ProgressPercent >= 40 && ValidPublicClueCount < reqCluesForStep)
            {
                if (string.IsNullOrEmpty(sampleReason))
                    sampleReason = $"阶段{s.StepIndex}已达{s.ProgressPercent}%，继续推进须全城先公开至少{reqCluesForStep}条有效线索(当前{ValidPublicClueCount}条)，请先走访交换情报并shareClue";
                continue;
            }

            // 禁止同一人独自连刷同一步（必须换另一位同伴协作接力，考验 AI 愿不愿意配合）
            if (s.ProgressPercent > 0 && s.LastContributorNpcId == actor.Id)
            {
                if (string.IsNullOrEmpty(sampleReason))
                    sampleReason = $"阶段{s.StepIndex}刚由你推进，须换另一位同伴协作接力验证（单人无法包办）";
                continue;
            }

            // 若该步需 KOL 统一领导且已达 50% 理论上限：无达标 KOL 或本市民属于单打独斗散客时，拦截碰壁，促使其去推举/加入 KOL！
            if (RequiresKolLeadership(s) && s.ProgressPercent >= 50 && (effectiveQualifiedKols == 0 || !actorHasKolTeam))
            {
                if (string.IsNullOrEmpty(sampleReason))
                {
                    sampleReason = effectiveQualifiedKols == 0
                        ? $"阶段{s.StepIndex}须由正式KOL(率>={reqKolFollowers}名追随者)带队统一完成，当前无达标KOL，请先推举/响应领袖"
                        : $"阶段{s.StepIndex}须由达标KOL(率>={reqKolFollowers}名追随者)及其阵营统一推进，单打独斗无法独立完成";
                }
                continue;
            }

            if (IsStepBlockedWaitingForAssets(s, cityToolCount, effectiveQualifiedKols, out string waitR))
            {
                if (!actorHasTool && onsiteTools == 0)
                {
                    if (string.IsNullOrEmpty(sampleReason)) sampleReason = waitR;
                    continue;
                }
            }

            if (s.ProgressPercent >= 60 && (s.RequiresToolOrResearch || isFinal))
            {
                int needTools = isFinal ? reqFinalTools : 1;
                int availTools = isFinal ? teamOrOnsiteTools : onsiteTools;
                if (availTools < needTools)
                {
                    if (string.IsNullOrEmpty(sampleReason))
                        sampleReason = isFinal && needTools > 1
                            ? $"阶段{s.StepIndex}最终执行须现场或所属KOL团队汇聚>={needTools}件实体装备(当前{availTools}件)，请先造装备或开车找专家28m内汇合"
                            : $"阶段{s.StepIndex}已进入60%+实操期，须本人持装备或与持装备专家在28m内面对面汇合(不可隔空借用)";
                    continue;
                }
                if (s.RequiresToolOrResearch && !actorHasTool && !actorIsSpec)
                {
                    if (string.IsNullOrEmpty(sampleReason))
                        sampleReason = $"阶段{s.StepIndex}已过半进入专业实操期，等待持装备/专业人员突破";
                    continue;
                }
            }
            else if (s.ProgressPercent >= 50 && s.RequiresToolOrResearch && !actorHasTool && !actorIsSpec)
            {
                if (string.IsNullOrEmpty(sampleReason))
                    sampleReason = $"阶段{s.StepIndex}已过半进入专业实操期，等待持装备/专业人员突破";
                continue;
            }

            // 4. 彻底终结“一堆人排着队暴力破解同一卡点”：
            //    当该步已连续受挫 >= 2 次（已召开全城会诊公开障碍），禁止无实质新准备的盲目重试！
            //    仅当：① 全城新造出装备或新诞生达标 KOL 团队；或 ② 行动者本人携实体装备且 28m 内已真实汇合协作同伴（或属达标 KOL 团队携装备）时才重新放行！
            if (s.ConsecutiveFailureCount >= 2)
            {
                bool cityAssetsImproved = cityToolCount > s.LastFailureCityToolsSnapshot
                    || qualifiedKolCount > s.LastFailureQualifiedKolsSnapshot;
                bool hasOnsitePartner = HasOnsiteCollaborator(actor, allAgents, radiusMeters: 28f);
                bool readyForJointStrike = actorHasTool && (hasOnsitePartner || actorHasKolTeam);

                if (!cityAssetsImproved && !readyForJointStrike)
                {
                    if (string.IsNullOrEmpty(sampleReason))
                    {
                        string shortGap = string.IsNullOrWhiteSpace(s.LastBottleneckFeedback)
                            ? "缺核心实体装备或现场多专业协作"
                            : (s.LastBottleneckFeedback.Length > 34 ? s.LastBottleneckFeedback[..34] : s.LastBottleneckFeedback);
                        sampleReason = $"阶段{s.StepIndex}已公开会诊卡点「{shortGap}」：禁止盲目单试，须先造对症装备(craftTool)、推举KOL统筹或找核心专家当面汇合(28m内)再联合突破";
                    }
                    continue;
                }
            }

            actionableCount++;
        }

        if (actionableCount == 0)
        {
            skipReason = string.IsNullOrEmpty(sampleReason)
                ? (coolingCount > 0 ? "所有可推进阶段均在物理核验冷却中" : "当前阶段正等待达标KOL或特殊装备就位")
                : sampleReason;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 本地轻量前置拦截（零 LLM 调用，防止低质量/重复失败方案白白击穿本地 KV Prefix Cache）：
    /// 1) 过短空泛文本（&lt; 6 有效字）；
    /// 2) 与最近 6 条失败记录高度相似（Bigram Jaccard >= 0.72 或完全包含），且全城装备/KOL 资产未新增。
    /// </summary>
    public bool IsDuplicateOrTrivialAttempt(
        string? approach,
        int actorId,
        int cityToolCount,
        int qualifiedKolCount,
        out string skipReason)
    {
        skipReason = string.Empty;
        string trimmed = (approach ?? string.Empty).Trim();
        if (trimmed.Length < 6)
        {
            skipReason = "破局方案过于简略，须提出具体排查/实操/协作步骤后再提交";
            return true;
        }

        // 检查是否全城已有新装备/新达标 KOL 突破当前瓶颈（有新资产则放行重新评审）
        var activeStep = GetCurrentActiveStep();
        bool assetsImproved = activeStep != null && activeStep.ConsecutiveFailureCount > 0
            && (cityToolCount > activeStep.LastFailureCityToolsSnapshot
                || qualifiedKolCount > activeStep.LastFailureQualifiedKolsSnapshot);
        if (assetsImproved)
            return false;

        int inspected = Math.Min(18, AttemptHistory.Count);
        for (int i = 0; i < inspected; i++)
        {
            var prev = AttemptHistory[i];
            if (prev.Advanced || prev.StepCompleted) continue;

            // 同一人重复提交与前次失败高度相似的内容，或全城近期刚失败过的几乎一致话术
            double sim = ComputeBigramJaccard(trimmed, prev.Approach);
            bool sameActorRepeat = prev.NpcId == actorId && sim >= 0.58;
            bool cityDuplicate = sim >= 0.72;
            if (sameActorRepeat || cityDuplicate)
            {
                skipReason = "该方案与近期刚受挫的尝试高度重复，请先补充新线索/造装备或换协作路径";
                return true;
            }
        }

        // 跨步骤防复读：禁止直接拿已攻克前序步骤（如第1步）的老话术刷后续步骤
        if (activeStep != null && IsCrossStepRepeatedApproach(activeStep.StepIndex, trimmed, out int prevStepIdx))
        {
            skipReason = $"该方案与第{prevStepIdx}步已完成话术高度雷同，请围绕第{activeStep.StepIndex}步专属目标提交新方案";
            return true;
        }

        return false;
    }

    private static double ComputeBigramJaccard(string a, string b)
    {
        string na = NormalizeCompactText(a);
        string nb = NormalizeCompactText(b);
        if (na.Length < 2 || nb.Length < 2)
            return string.Equals(na, nb, StringComparison.Ordinal) ? 1.0 : 0.0;
        if (na.Contains(nb, StringComparison.Ordinal) || nb.Contains(na, StringComparison.Ordinal))
        {
            int minLen = Math.Min(na.Length, nb.Length);
            int maxLen = Math.Max(na.Length, nb.Length);
            if (minLen >= 6 && minLen / (double)maxLen >= 0.72)
                return 0.85;
        }

        var setA = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < na.Length - 1; i++)
            setA.Add(na.Substring(i, 2));
        var setB = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < nb.Length - 1; i++)
            setB.Add(nb.Substring(i, 2));

        int inter = 0;
        foreach (string bg in setA)
            if (setB.Contains(bg)) inter++;
        int union = setA.Count + setB.Count - inter;
        return union > 0 ? inter / (double)union : 0.0;
    }

    private static string NormalizeCompactText(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c)) continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 校验行动者身边 28m 内是否已有至少 1 位存活且不同职业/持装备的同伴真实面对面汇合（真协作而非嘴上喊口号）
    /// </summary>
    public static bool HasOnsiteCollaborator(NPCAgent actor, IReadOnlyList<NPCAgent>? allAgents, float radiusMeters = 28f)
    {
        if (allAgents == null) return false;
        float r2 = radiusMeters * radiusMeters;
        for (int i = 0; i < allAgents.Count; i++)
        {
            var peer = allAgents[i];
            if (!peer.IsAlive || peer.HasEscapedRegion || peer.Id == actor.Id) continue;
            float dx = peer.X - actor.X;
            float dz = peer.Z - actor.Z;
            if (dx * dx + dz * dz <= r2)
            {
                if (peer.EquippedTool != null || IsSpecialistOccupation(peer.Occupation) || peer.KnownClues.Count > 0 || peer.IsKol)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 为 AI 生成绝不剧透的当前「全城危机协同会诊展板」：
    /// 包含已公开线索、各阶段进度、已暴露的真实卡点（来自全城会诊通报）、禁止盲试指令、以及城内核心专业人物与已有实体装备名录，
    /// 让 NPC 真正用 AI 分析缺什么人与装备、该找谁合作/推举谁当 KOL，而不是一个个暴力碰壁！
    /// </summary>
    public object BuildNonSpoilerBoardForAi() => BuildNonSpoilerBoardForAi(currentSimHour: -1f, cityToolCount: 1, qualifiedKolCount: 1, allAgents: null);

    public object BuildNonSpoilerBoardForAi(float currentSimHour, int cityToolCount, int qualifiedKolCount, IReadOnlyList<NPCAgent>? allAgents = null)
    {
        var solvedNames = Steps.Where(s => s.IsSolved).Select(s => $"第{s.StepIndex}步:{s.GoalTitle}").ToList();
        var stageProgress = Steps.Select(s => $"阶段{s.StepIndex}:{(s.IsSolved ? "已破" : $"{s.ProgressPercent}%")}").ToArray();
        string? deployStatus = FinalDeploymentActive
            ? $"最终物理部署进行中({FinalDeploymentElapsedHours:F1}h/{FinalDeploymentRequiredHours:F1}h，需同伴与工具协作加速)"
            : null;

        var waitingNotes = new List<string>(4);
        var sharedBottlenecks = new List<string>(3);
        int evalCount = 0;
        int blockedOrCoolingCount = 0;
        bool needsKolLeadershipNow = false;
        bool hasRepeatedBottleneck = false;

        int reqKolFollowersForBoard = Math.Max(2, DifficultySpec.RequiredKolFollowers);
        int effectiveQualKolsForBoard = allAgents != null ? CountQualifiedKols(allAgents, reqKolFollowersForBoard) : qualifiedKolCount;
        if (currentSimHour >= 0f)
        {
            var evalSteps = GetEvaluableSteps();
            evalCount = evalSteps.Count;
            for (int i = 0; i < evalSteps.Count; i++)
            {
                var s = evalSteps[i];
                if (RequiresKolLeadership(s) && effectiveQualKolsForBoard == 0)
                    needsKolLeadershipNow = true;

                if (s.ConsecutiveFailureCount >= 1 && !string.IsNullOrWhiteSpace(s.LastBottleneckFeedback))
                {
                    string fb = s.LastBottleneckFeedback.Length > 48 ? s.LastBottleneckFeedback[..48] : s.LastBottleneckFeedback;
                    sharedBottlenecks.Add($"阶段{s.StepIndex}(进度{s.ProgressPercent}%·连挫{s.ConsecutiveFailureCount}次): {fb}");
                }

                float remCool = GetRemainingStepCooldownHours(s, currentSimHour);
                if (remCool > 0.05f)
                {
                    waitingNotes.Add($"阶段{s.StepIndex}正在现场核验冷却(余{remCool:F1}h)，期间重复提交无效");
                    blockedOrCoolingCount++;
                }
                else if (s.ConsecutiveFailureCount >= 2)
                {
                    hasRepeatedBottleneck = true;
                    waitingNotes.Add($"阶段{s.StepIndex}已触发全城会诊：单人/空手重复盲试已锁定无效，须先造对症装备(craftTool)、找核心专家驾车面对面汇合(goto_npc)或推举KOL统筹后再联合出手");
                    blockedOrCoolingCount++;
                }
                else if (IsStepBlockedWaitingForAssets(s, cityToolCount, effectiveQualKolsForBoard, out string waitR))
                {
                    waitingNotes.Add(waitR);
                    blockedOrCoolingCount++;
                }
            }
        }

        // 精简汇总城内核心专业人才与已有实体装备清单（最多 6 条，严守 Token 预算），让 AI 看清全城现有资源与缺口！
        string[]? cityKeyAssets = null;
        if (allAgents != null && allAgents.Count > 0)
        {
            var keyList = new List<(int Score, string Line)>(8);
            for (int i = 0; i < allAgents.Count; i++)
            {
                var a = allAgents[i];
                if (!a.IsAlive || a.HasEscapedRegion) continue;
                bool isSpec = IsSpecialistOccupation(a.Occupation);
                bool hasTool = a.EquippedTool != null;
                if (!isSpec && !hasTool && !a.IsKol) continue;

                int sc = (hasTool ? 30 : 0) + (isSpec ? 20 : 0) + (a.IsKol ? 25 : 0) + Math.Min(12, a.KnownClues.Count * 3);
                string toolTag = hasTool ? $"·装备:{a.EquippedTool!.Name}" : "·无装备";
                string kolTag = a.IsKol ? $"·KOL({a.FollowerCount}人)" : string.Empty;
                keyList.Add((sc, $"#{a.Id}{a.Name}({a.Occupation}{kolTag}{toolTag}·坐标({a.X:F0},{a.Z:F0}))"));
            }
            if (keyList.Count > 0)
            {
                keyList.Sort((x, y) => y.Score.CompareTo(x.Score));
                cityKeyAssets = keyList.Take(6).Select(k => k.Line).ToArray();
            }
        }

        bool pauseCrisisAttempts = evalCount > 0 && blockedOrCoolingCount >= evalCount;
        string? meetingDirective = hasRepeatedBottleneck
            ? "【全城会诊共识】严禁继续暴力盲试crisisAction！请冷静分析sharedBottlenecks缺口与cityKeyAssets现有资源：①你是对应专家且缺装备→先用craftTool造出对症实体装备；②需要跨专业协同→用movePlan(goto_npc)开车去找对应专家面对面汇合并在广场@通知；③缺全城统筹→先用becomeKol/endorseNpcId推举领袖带队开会！凑齐人与装备再由团队提交突破！"
            : null;

        var activeStepForVenue = GetCurrentActiveStep();
        string? activeStepVenue = null;
        if (activeStepForVenue != null && !string.IsNullOrWhiteSpace(activeStepForVenue.VenueHint)
            && !activeStepForVenue.VenueHint.Equals("any", StringComparison.OrdinalIgnoreCase))
        {
            string lmName = AutonomousMovePlan.FormatLandmarkName(activeStepForVenue.VenueHint);
            activeStepVenue = $"当前步骤{activeStepForVenue.StepIndex}建议分散前往:{activeStepForVenue.VenueHint}({lmName})，尽量驾车赴不同任务点协同，避免全员挤在同处";
        }
        string? spreadHint = BuildSpreadSuggestion(allAgents);

        return new
        {
            canPreventBeforeIgnite = !IsFullySolved,
            complexityTier = DifficultySpec.TierLabel,
            solvedSteps = $"{SolvedStepCount}/{TotalStepCount}",
            stageProgress,
            activeStepVenue,
            spreadHint,
            finalDeployment = deployStatus,
            pauseCrisisAttempts,
            stopBlindRetry = hasRepeatedBottleneck,
            needsKolLeadership = needsKolLeadershipNow,
            sharedBottlenecks = sharedBottlenecks.Count > 0 ? sharedBottlenecks.ToArray() : null,
            meetingDirective,
            cityKeyAssets,
            currentBottlenecks = waitingNotes.Count > 0 ? waitingNotes.ToArray() : null,
            cityPreparedness = currentSimHour >= 0f
                ? $"全城有效公开线索:{ValidPublicClueCount}条, 自制工具:{cityToolCount}件(终步需>={DifficultySpec.RequiredFinalTools}件), 达标KOL团队(>={reqKolFollowersForBoard + 1}人):{effectiveQualKolsForBoard}支, 协作收口需>={DifficultySpec.MinExecutionResponders}位不同市民接力(40%+须28m内现场协同或持装备,60%+须现场真持装备,终步敲定后须耗时{DifficultySpec.FinalDeploymentHours:F1}h物理部署)"
                : null,
            completedMilestones = solvedNames.Count > 0 ? solvedNames : null,
            publicClues = DiscoveredClues.Count > 0
                ? DiscoveredClues.Where(c => !c.StartsWith("[已证伪]", StringComparison.Ordinal)).TakeLast(6).ToArray()
                : null
        };
    }

    private static string? BuildSpreadSuggestion(IReadOnlyList<NPCAgent>? allAgents)
    {
        if (allAgents == null || allAgents.Count < 6) return null;
        int crowdedClusters = 0;
        float clusterX = 0f, clusterZ = 0f;
        int maxNear = 0;
        for (int i = 0; i < allAgents.Count; i++)
        {
            var a = allAgents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.ShelteredInId.HasValue || a.IsBoardedEvacAircraft) continue;
            int near = 0;
            for (int j = 0; j < allAgents.Count; j++)
            {
                var b = allAgents[j];
                if (!b.IsAlive || b.HasEscapedRegion || b.ShelteredInId.HasValue || b.IsBoardedEvacAircraft) continue;
                float dx = a.X - b.X;
                float dz = a.Z - b.Z;
                if (dx * dx + dz * dz <= 20f * 20f) near++;
            }
            if (near >= 4 && near > maxNear)
            {
                maxNear = near;
                clusterX = a.X;
                clusterZ = a.Z;
                crowdedClusters++;
            }
        }
        if (crowdedClusters == 0) return null;
        return $"({clusterX:F0},{clusterZ:F0})附近已聚集{maxNear}人，其余人建议分散驾车前往hospital/library/supermarket/south_gate/east_suburb/west_suburb同步推进";
    }

    /// <summary>
    /// 终局复盘专用：完整揭晓本局随机生成的隐藏真相与全部 3 步解题流程
    /// </summary>
    public List<string> BuildEndgameSecretRevealLines()
    {
        var lines = new List<string>(Steps.Count + 2)
        {
            $"《{Title}》— 隐藏根源：{SecretRootCause}"
        };
        for (int i = 0; i < Steps.Count; i++)
        {
            var s = Steps[i];
            string status = s.IsSolved ? $"✅ 已由 {s.SolvedBySummary} 攻克" : $"❌ 未破解({s.ProgressPercent}%)";
            lines.Add($"  第{s.StepIndex}步【{s.GoalTitle}】({status})：{s.SecretMethodSummary}（关键职业:{s.SuggestedProfessions}）");
        }
        return lines;
    }

    /// <summary>
    /// 高随机度程序化动态兜底生成器（离线 Mock 或本地 LLM 暂未连接时，仍保证每局不同且贴合灾难与职业）
    /// </summary>
    public static CrisisSolutionPlan CreateRandomizedFallback(string disasterName, IReadOnlyList<NPCAgent> agents, int seed)
    {
        var rng = new Random(seed ^ 0x71F2A3);
        string docJob = PickExistingJob(agents, new[] { "医生", "外科", "疾控", "药", "护士" }, "医疗人员");
        string engJob = PickExistingJob(agents, new[] { "工程", "电网", "通信", "建筑", "程序", "消防" }, "技术专家");
        string leadJob = PickExistingJob(agents, new[] { "主任", "记者", "教授", "教师", "警察", "刑警", "交警", "退伍" }, "协调代表");

        int variant = rng.Next(0, 3);
        if (IsKaijuDisaster(disasterName))
        {
            return new CrisisSolutionPlan
            {
                Title = variant == 0 ? "巨兽低频声呐驱离联合协议" : "海岸与山脚次声波防线计划",
                SecretRootCause = "远古巨型生物被异常地脉与高频电磁噪点吸引逼近城区，须定位异常源、破译弱点频率、动员防线并多点协同启动次声波/电磁驱离阵列。",
                DisasterType = disasterName,
                GeneratedByLlm = false,
                Steps = new List<CrisisStep>
                {
                    new()
                    {
                        StepIndex = 1, GoalTitle = "声呐/地脉异常定位",
                        SecretMethodSummary = $"由{engJob}赴南门/东郊海岸检测低频声呐与地脉震波，锁定巨兽逼近航道",
                        SuggestedProfessions = engJob, VenueHint = "south_gate",
                        RequiresCollaboration = false, RequiresToolOrResearch = false, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "已锁定巨兽外围游弋轨迹与地脉共振带！下一步需比对生物低频弱点"
                    },
                    new()
                    {
                        StepIndex = 2, GoalTitle = "生物弱点频率破译",
                        SecretMethodSummary = $"由{docJob}与{engJob}在资料馆核对频谱样本，破译可扰乱巨兽神经的次声频段",
                        SuggestedProfessions = $"{docJob}、{engJob}", VenueHint = "library",
                        RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "成功测得巨兽敏感低频窗口！须由社区代表动员疏散并划定驱离防线"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "KOL 疏散与防线动员",
                        SecretMethodSummary = $"由{leadJob}联合各派系疏导露天市民并落实海岸/山脚前沿清场分工",
                        SuggestedProfessions = $"{leadJob}、{engJob}", VenueHint = "center",
                        RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = true,
                        UnlockClueOnComplete = "防线与避险通道已清空，急需抢制实体次声波/电磁驱离装备！"
                    },
                    new()
                    {
                        StepIndex = 4, GoalTitle = "研制实体次声波/电磁驱离装备",
                        SecretMethodSummary = $"由{engJob}与同伴在医院/西郊工坊赶制次声波发射器或高功率电磁干扰组件",
                        SuggestedProfessions = $"{engJob}、{docJob}", VenueHint = "west_suburb",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "首套驱离装备样机完工！须立即送往前沿阵地完成布设供能"
                    },
                    new()
                    {
                        StepIndex = 5, GoalTitle = "海岸/山脚前沿布设供能",
                        SecretMethodSummary = $"由{engJob}与救援人员在东郊海岸与北山脚架设驱离节点并接入应急电网",
                        SuggestedProfessions = engJob, VenueHint = "east_suburb",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "多点发射阵列供电就绪！只待全城协同全功率启动击退巨兽"
                    },
                    new()
                    {
                        StepIndex = 6, GoalTitle = "多点协同全功率启动击退",
                        SecretMethodSummary = $"由{leadJob}统筹各点位同步拉闸启阵，释放全功率次声波/电磁脉冲驱离巨兽",
                        SuggestedProfessions = $"{leadJob}、{engJob}", VenueHint = "center",
                        RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = true,
                        UnlockClueOnComplete = "全功率驱离阵列共振成功，巨兽群被迫退回深海与外域！"
                    }
                },
                InitialClues = new List<InitialCrisisClue>
                {
                    new("工", "海岸声呐与地脉仪连续录到超低频巨响，疑似有庞大生物正从外海或岩山外缘逼近"),
                    new("医", "资料馆馆藏生物声学档案显示某些巨兽极度厌恶特定次声与强电磁频段"),
                    new("主", "若能赶在巨兽登岸前完成疏散动员并在多点同时架设驱离阵列，或许能无伤逼退它")
                }
            };
        }

        if (disasterName.Contains("瘟疫", StringComparison.Ordinal)
            || disasterName.Contains("病毒", StringComparison.Ordinal)
            || disasterName.Contains("孢子", StringComparison.Ordinal)
            || disasterName.Contains("毒", StringComparison.Ordinal)
            || disasterName.Contains("酸雨", StringComparison.Ordinal)
            || disasterName.Contains("菌", StringComparison.Ordinal)
            || disasterName.Contains("核", StringComparison.Ordinal))
        {
            return new CrisisSolutionPlan
            {
                Title = variant == 0 ? "变异气溶胶源头阻断案" : "医院冷链毒株中和协议",
                SecretRootCause = "首批异常发热样本源自城西冷链泄漏，必须在扩散前完成样本比对、配制阻断剂并达成全城防护共识。",
                DisasterType = disasterName,
                GeneratedByLlm = false,
                Steps = new List<CrisisStep>
                {
                    new()
                    {
                        StepIndex = 1, GoalTitle = "锁定零号异常样本特征",
                        SecretMethodSummary = $"由{docJob}或相关人员前往西区医院/资料馆核查首批病历与传播路径",
                        SuggestedProfessions = docJob, VenueHint = "hospital",
                        RequiresCollaboration = false, RequiresToolOrResearch = false, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "化验确认病原怕强氧化与特定复合抑菌剂，需尽快研制抑制喷雾或阻断药剂"
                    },
                    new()
                    {
                        StepIndex = 2, GoalTitle = "研制复合抑制药剂/防毒装置",
                        SecretMethodSummary = $"结合医院样本线索研制针对性医疗抑制药剂或高效过滤装置",
                        SuggestedProfessions = $"{docJob}、{engJob}", VenueHint = "west_suburb",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "首剂抑制方案验证有效！最后一步需由社区/派系代表达成共识，全城协同分发隔离"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "促成全城协同防护与投放共识",
                        SecretMethodSummary = $"由{leadJob}联合医疗与各派代表沟通协调，停止恐慌争斗完成全城阻断部署",
                        SuggestedProfessions = $"{leadJob}、{docJob}", VenueHint = "supermarket",
                        RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = true,
                        UnlockClueOnComplete = "全城协同投放抑制剂成功，零号疫源被彻底封堵！"
                    }
                },
                InitialClues = new List<InitialCrisisClue>
                {
                    new("医", "西区医院今晨接诊到三例诡异高热，普通退烧药完全无效，疑似存在单一污染源"),
                    new("工", "城西通风管网监测到异常微粒读数，若能和医疗人员核对数据或许能找到阻断办法"),
                    new("主", "街面已出现恐慌传言，若各派各自为政恐怕来不及统一防控")
                }
            };
        }

        if (disasterName.Contains("战争", StringComparison.Ordinal))
        {
            return new CrisisSolutionPlan
            {
                Title = variant == 0 ? "误判防空频段外交停火案" : "平民安全走廊三方和平谈判",
                SecretRootCause = "交战双方因城中通信频段干扰误判本城为军事据点，若修复民用识别信标并联合派系签署中立停火外交电文即可避免轰炸。",
                DisasterType = disasterName,
                GeneratedByLlm = false,
                Steps = new List<CrisisStep>
                {
                    new()
                    {
                        StepIndex = 1, GoalTitle = "破译军方加密广播与误判源头",
                        SecretMethodSummary = $"由{engJob}排查通信干扰并在资料馆/城区截获轰炸坐标预警电文",
                        SuggestedProfessions = engJob, VenueHint = "library",
                        RequiresCollaboration = false, RequiresToolOrResearch = false, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "截获电文显示外部指挥部误将本城标为武装补给点，需搭建民用中立识别应答器"
                    },
                    new()
                    {
                        StepIndex = 2, GoalTitle = "组装民用中立识别发射装置",
                        SecretMethodSummary = $"由{engJob}联合同伴自制高功率民用识别信标或中继电台",
                        SuggestedProfessions = engJob, VenueHint = "east_suburb",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "中立信号已连通外交热线！最后需各方领袖停止内斗，联名发起和平谈判声明"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "达成跨派系停火协议并外交和谈",
                        SecretMethodSummary = $"由{leadJob}与各方代表达成停火和平共识，通过中立热线完成停火外交谈判",
                        SuggestedProfessions = $"{leadJob}、外交协调者", VenueHint = "south_gate",
                        RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = true,
                        UnlockClueOnComplete = "外交和平谈判成功！轰炸指令在最后时刻取消，城市免遭战火！"
                    }
                },
                InitialClues = new List<InitialCrisisClue>
                {
                    new("通", "民用无线电台收到一段不断重复的加密识别码，似乎在索要本城的非武装确认信号"),
                    new("记", "外部新闻渠道称对方误以为城内有重武装集结，也许和平外交谈判还有转机"),
                    new("退", "防空雷达出现异常锁定，单靠挖防空洞很难保住全城，需要懂通信的人查清频段")
                }
            };
        }

        if (disasterName.Contains("外星", StringComparison.Ordinal))
        {
            return new CrisisSolutionPlan
            {
                Title = "电离层星际首触和平应答案",
                SecretRootCause = "高空不明飞行物正在探测地磁谐波，若能破译其数学脉冲并构造善意和平共鸣信标达成跨文明沟通，轨道洗地将被中止。",
                DisasterType = disasterName,
                GeneratedByLlm = false,
                Steps = new List<CrisisStep>
                {
                    new()
                    {
                        StepIndex = 1, GoalTitle = "解码电离层异常数学脉冲",
                        SecretMethodSummary = $"由{engJob}在抗灾资料馆比对异常电磁读数，识别出非敌意的质数询问信号",
                        SuggestedProfessions = engJob, VenueHint = "library",
                        RequiresCollaboration = false, RequiresToolOrResearch = false, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "脉冲其实是文明筛查问答！需要自制低频谐波和平应答器作出数学回应"
                    },
                    new()
                    {
                        StepIndex = 2, GoalTitle = "研制星际和平应答谐振器",
                        SecretMethodSummary = $"由{engJob}与同伴分工制造低频电磁谐振信标装置",
                        SuggestedProfessions = engJob, VenueHint = "west_suburb",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "应答器已就绪，但全城混乱动武会触发误判敌意，需促成全城克制并发送和平外交信号"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "全城克制静默完成星际外交对话",
                        SecretMethodSummary = $"由{leadJob}协调各方停止骚乱，协同发射和平应答完成星际和谈",
                        SuggestedProfessions = $"{leadJob}、{engJob}", VenueHint = "north_camp",
                        RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = true,
                        UnlockClueOnComplete = "外星母舰收到和平应答后解除轨道武器锁定，悄然撤离大气层！"
                    }
                },
                InitialClues = new List<InitialCrisisClue>
                {
                    new("工", "高空电磁干扰呈现出规律的质数脉冲序列，不像单纯的武器破坏，更像某种试探信号"),
                    new("教", "资料馆里的无线电频谱档案或许能帮助破译天空中奇怪的周期性回波"),
                    new("医", "极少数市民听到高空低频嗡鸣，大家一旦恐慌开火恐怕会彻底激怒来客")
                }
            };
        }

        if (disasterName.Contains("僵尸", StringComparison.Ordinal))
        {
            return new CrisisSolutionPlan
            {
                Title = "零号神经毒素拦截血清案",
                SecretRootCause = "地下实验室泄露的狂躁神经毒素正沿下水与急诊渠道酝酿扩散，必须在零号群体彻底失控前查明毒理、配制镇静阻断剂并精准封控。",
                DisasterType = disasterName,
                GeneratedByLlm = false,
                Steps = new List<CrisisStep>
                {
                    new()
                    {
                        StepIndex = 1, GoalTitle = "追踪零号异常咬伤病例毒理",
                        SecretMethodSummary = $"由{docJob}与警员在西区医院核查异常狂躁伤员血液，确认毒素畏惧镇静与声波干扰",
                        SuggestedProfessions = docJob, VenueHint = "hospital",
                        RequiresCollaboration = false, RequiresToolOrResearch = false, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "毒理明晰！需尽快配制神经阻断血清或高分贝驱离装置压制潜伏暴走"
                    },
                    new()
                    {
                        StepIndex = 2, GoalTitle = "配制神经阻断血清与隔离装备",
                        SecretMethodSummary = $"由{docJob}联合{engJob}研制阻断剂或防咬隔离装备",
                        SuggestedProfessions = $"{docJob}、{engJob}", VenueHint = "library",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "阻断剂研制成功！最后需要全城协作有序配合筛查与隔离封控零号源头"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "全城协同封控零号源头消除尸潮",
                        SecretMethodSummary = $"由{leadJob}联合警医与各阵营停止内耗，完成零号源头精准清零与防护",
                        SuggestedProfessions = $"{leadJob}、{docJob}", VenueHint = "south_gate",
                        RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = true,
                        UnlockClueOnComplete = "零号神经毒素源被彻底封控中和，尸潮危机在萌芽期被消灭！"
                    }
                },
                InitialClues = new List<InitialCrisisClue>
                {
                    new("医", "西区医院急诊刚收治两名极度狂躁咬人的怪病患者，血液里检出未知神经兴奋毒素"),
                    new("警", "城南仓库附近有异常失控骚动，普通劝阻无效，急需医院方面给出医学定性"),
                    new("药", "若能拿到医院的血样成分，利用现有镇静剂和原料或许能配出应急阻断剂")
                }
            };
        }

        if (IsWaterFloodDisaster(disasterName))
        {
            return new CrisisSolutionPlan
            {
                Title = variant == 0 ? "防波堤倒灌封闸导流案" : "沿海潮涌泄洪分流工程",
                SecretRootCause = "异常风暴潮叠加地下暗渠水位顶托即将引发超级倒灌，若及时排查主闸口渗漏、制备止水气囊与移动排水泵并全城协同封闸导流，即可化解漫城水灾。",
                DisasterType = disasterName,
                GeneratedByLlm = false,
                Steps = new List<CrisisStep>
                {
                    new()
                    {
                        StepIndex = 1, GoalTitle = "勘测防波堤与倒灌潮涌源头",
                        SecretMethodSummary = $"由{engJob}联合值守员核验沿岸水位计与防波堤闸门状态，定位倒灌涌入口",
                        SuggestedProfessions = engJob, VenueHint = "south_gate",
                        RequiresCollaboration = false, RequiresToolOrResearch = false, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "已锁定沿河主闸口与两处堤脚管涌点！急需制作止水气囊与移动排水泵组件"
                    },
                    new()
                    {
                        StepIndex = 2, GoalTitle = "制作止水围堰与应急排水组件",
                        SecretMethodSummary = $"由{engJob}与同伴协作筹备防水沙袋围堰、止水气囊及抽排水泵设备",
                        SuggestedProfessions = engJob, VenueHint = "east_suburb",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "止水围堰与排水组件装配就绪！最后需全城协同封闸导流并组织低洼片区撤往高地"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "全城协同封闸导流与高地撤离",
                        SecretMethodSummary = $"由{leadJob}统筹各街区同步落闸启泵导流，引导市民沿北山通道有序避洪",
                        SuggestedProfessions = $"{leadJob}、{engJob}", VenueHint = "north_camp",
                        RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = true,
                        UnlockClueOnComplete = "防波堤主闸成功合龙并完成分流排水，超级倒灌潮峰被安全导走！"
                    }
                },
                InitialClues = new List<InitialCrisisClue>
                {
                    new("工", "沿岸潮位监测读数异常跃升，低洼排水渠出现反向冒水征兆，须尽快勘测堤岸闸口"),
                    new("救", "防波堤外侧浪高持续逼近警戒线，单靠普通砂土挡不住倒灌，急需止水围堰与排水设备"),
                    new("主", "河岸低洼街区居民尚未接到统一导流安排，需要有人统筹封闸与高地疏散路线")
                }
            };
        }

        // 默认：城市特大火灾（或复合火灾）动态随机化解方案
        return new CrisisSolutionPlan
        {
            Title = variant == 0 ? "高压燃气管网连锁泄压案" : "城区电网过载阻燃隔离工程",
            SecretRootCause = "持续干热大风叠加地下老旧燃气/电网超载即将引发全城连环爆燃，若提前定位高压节点、抢制阻燃泄压工具并协同疏通隔离带即可避免特大火灾。",
            DisasterType = disasterName,
            GeneratedByLlm = false,
            Steps = new List<CrisisStep>
            {
                new()
                {
                    StepIndex = 1, GoalTitle = "查明地下高压燃气与电网隐患点",
                    SecretMethodSummary = $"由{engJob}排查城区管网并在资料馆核对管线图纸，定位连锁引爆主阀",
                    SuggestedProfessions = engJob, VenueHint = "library",
                    RequiresCollaboration = false, RequiresToolOrResearch = false, RequiresDiplomacy = false,
                    UnlockClueOnComplete = "已锁定城区老旧主阀和超载变电站！需要抢制专业阻燃泄压工具前往抢修"
                },
                new()
                {
                    StepIndex = 2, GoalTitle = "研制专业阻燃泄压抢修装备",
                    SecretMethodSummary = $"由{engJob}与同伴分工制作阻燃灭火/泄压工具并赶赴隐患区作业",
                    SuggestedProfessions = engJob, VenueHint = "west_suburb",
                    RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                    UnlockClueOnComplete = "隐患主阀已初步降压！最后需要全城协作开辟防火隔离带并熄灭明火隐患"
                },
                new()
                {
                    StepIndex = 3, GoalTitle = "全城协同断电泄压与清理隔离带",
                    SecretMethodSummary = $"由{leadJob}联合各派系放下抢粮内斗，统一协调完成防火隔离与安全断电",
                    SuggestedProfessions = $"{leadJob}、{engJob}", VenueHint = "east_suburb",
                    RequiresCollaboration = true, RequiresToolOrResearch = false, RequiresDiplomacy = true,
                    UnlockClueOnComplete = "主阀彻底安全泄压、隔离带全部就位，特大火灾隐患被成功解除！"
                }
            },
            InitialClues = new List<InitialCrisisClue>
            {
                new("工", "城区地下管网气压表异常飙升，再叠加热风恐怕几小时内就会引发连环爆燃"),
                new("消", "干燥风速不断增大，光靠事后救火来不及，必须找懂管网图纸的人查明源头主阀"),
                new("主", "超市和主干道已有慌乱迹象，如果大家齐心清理易燃堆物配合抢修或许能保住全城")
            }
        };
    }

    private static bool IsKaijuDisaster(string disasterName)
    {
        if (string.IsNullOrWhiteSpace(disasterName)) return false;
        return disasterName.Contains("怪兽", StringComparison.Ordinal)
            || disasterName.Contains("巨兽", StringComparison.Ordinal)
            || disasterName.Contains("巨蜥", StringComparison.Ordinal)
            || disasterName.Contains("巨猿", StringComparison.Ordinal)
            || disasterName.Contains("翼皇", StringComparison.Ordinal)
            || disasterName.Contains("钻地兽", StringComparison.Ordinal)
            || disasterName.Contains("母巢", StringComparison.Ordinal);
    }

    private static bool IsWaterFloodDisaster(string disasterName)
    {
        if (string.IsNullOrWhiteSpace(disasterName)) return false;
        return disasterName.Contains("海啸", StringComparison.Ordinal)
            || disasterName.Contains("倒灌", StringComparison.Ordinal)
            || disasterName.Contains("洪水", StringComparison.Ordinal)
            || disasterName.Contains("洪涝", StringComparison.Ordinal)
            || disasterName.Contains("内涝", StringComparison.Ordinal)
            || disasterName.Contains("潮", StringComparison.Ordinal)
            || disasterName.Contains("暴雨", StringComparison.Ordinal)
            || disasterName.Contains("泥石流", StringComparison.Ordinal)
            || disasterName.Contains("淹", StringComparison.Ordinal);
    }

    private static bool IsBioToxicDisaster(string disasterName)
    {
        if (string.IsNullOrWhiteSpace(disasterName)) return false;
        return disasterName.Contains("瘟疫", StringComparison.Ordinal)
            || disasterName.Contains("病毒", StringComparison.Ordinal)
            || disasterName.Contains("孢子", StringComparison.Ordinal)
            || disasterName.Contains("毒", StringComparison.Ordinal)
            || disasterName.Contains("酸雨", StringComparison.Ordinal)
            || disasterName.Contains("菌", StringComparison.Ordinal);
    }

    private static string PickExistingJob(IReadOnlyList<NPCAgent> agents, string[] keywords, string fallback)
    {
        for (int i = 0; i < agents.Count; i++)
        {
            string occ = agents[i].Occupation;
            for (int k = 0; k < keywords.Length; k++)
                if (occ.Contains(keywords[k], StringComparison.Ordinal)) return occ;
        }
        return fallback;
    }
}
