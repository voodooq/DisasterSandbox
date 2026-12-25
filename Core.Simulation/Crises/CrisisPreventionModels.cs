using System.Text;
using Core.Simulation.Agents;

namespace Core.Simulation.Crises;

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
        "north_camp"   => "北山安全区",
        "library"      => "城市抗灾资料馆",
        "hospital"     => "西区医院",
        "supermarket"  => "东区超市",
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
}

/// <summary>
/// 单条初始碎片线索（开局时随机秘密分发给不同专业/身份的 NPC，无人知晓全貌）
/// </summary>
public sealed record InitialCrisisClue(
    string PreferredOccupationKeyword,
    string ClueText);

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
    public List<CrisisStep> Steps { get; init; } = new(4);
    public List<InitialCrisisClue> InitialClues { get; init; } = new(4);

    /// <summary>
    /// 通过 NPC 公开喊话、面对面碰头或阶段突破已经浮出水面的线索池（硬上限 8 条）
    /// </summary>
    public List<string> DiscoveredClues { get; } = new(8);
    public List<CrisisAttemptRecord> AttemptHistory { get; } = new(24);

    public int SolvedStepCount => Steps.Count(s => s.IsSolved);
    public int TotalStepCount => Steps.Count;
    public bool IsFullySolved => Steps.Count > 0 && Steps.All(s => s.IsSolved);

    public CrisisStep? GetCurrentActiveStep()
    {
        for (int i = 0; i < Steps.Count; i++)
            if (!Steps[i].IsSolved) return Steps[i];
        return null;
    }

    /// <summary>
    /// 返回当前逻辑上允许推进的所有未解步骤（解除强制线性死锁）：
    /// - 前两个独立维度（StepIndex <= 2，如溯源定位 vs 机理/频段破解）可并行/乱序推进；
    /// - 最终汇总执行步骤（StepIndex >= 3）在前序至少已突破 1 步或前序均已完成时开放评估。
    /// </summary>
    public List<CrisisStep> GetEvaluableSteps()
    {
        var result = new List<CrisisStep>(Steps.Count);
        if (Steps.Count == 0) return result;

        int unsolvedEarly = 0;
        int solvedEarly = 0;
        for (int i = 0; i < Steps.Count; i++)
        {
            var s = Steps[i];
            if (s.StepIndex <= 2)
            {
                if (s.IsSolved) solvedEarly++;
                else { unsolvedEarly++; result.Add(s); }
            }
        }

        // 若前序已有至少 1 步突破，或前序全部解开（或本方案不足 3 步），则后续汇总步骤也可进入评估
        for (int i = 0; i < Steps.Count; i++)
        {
            var s = Steps[i];
            if (s.StepIndex > 2 && !s.IsSolved && (unsolvedEarly == 0 || solvedEarly >= 1))
                result.Add(s);
        }

        if (result.Count == 0)
        {
            var first = GetCurrentActiveStep();
            if (first != null) result.Add(first);
        }
        return result;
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
            "信号塔", "残骸", "图纸", "档案", "数据", "机理", "抑制", "消杀", "净化"
        };
        for (int i = 0; i < resolutionIntentTokens.Length; i++)
            if (t.Contains(resolutionIntentTokens[i], StringComparison.OrdinalIgnoreCase))
                return true;

        // 若完全没有解谜词，且属于典型的纯日常求生/避难/抢粮/发口罩/撤离话语，则直接拦截不送裁判
        string[] pureSurvivalTokens =
        {
            "进掩体", "躲掩体", "建掩体", "建防空洞", "加固", "存粮", "分粮", "抢粮", "抢盐", "囤粮",
            "找食物", "买粮", "去超市", "去北山", "撤离", "逃离", "跑路", "带人撤", "撤向", "急救站",
            "发口罩", "做口罩", "湿布口罩", "滤毒面具", "包扎", "止血", "互助", "求救", "收留", "入驻"
        };
        for (int i = 0; i < pureSurvivalTokens.Length; i++)
            if (t.Contains(pureSurvivalTokens[i], StringComparison.Ordinal))
                return false;

        // 纯逃跑/抢粮动作且无任何解谜词，拦截
        if (chosenAction is ActionType.LootSupplies or ActionType.FleeDanger)
            return false;

        return false;
    }

    public bool TryAddPublicClue(string clue)
    {
        if (!IsCleanCrisisClue(clue)) return false;
        string trimmed = clue.Trim();
        if (trimmed.Length > 56) trimmed = trimmed[..56];
        if (DiscoveredClues.Any(c => string.Equals(c, trimmed, StringComparison.Ordinal))) return false;
        DiscoveredClues.Add(trimmed);
        if (DiscoveredClues.Count > 8)
            DiscoveredClues.RemoveAt(0);
        return true;
    }

    /// <summary>
    /// 为 AI 生成绝不剧透的当前公开展板：只包含已公开线索、已攻克阶段与各阶段匿名进度（支持并行推进），绝不泄露未解内容
    /// </summary>
    public object BuildNonSpoilerBoardForAi()
    {
        var solvedNames = Steps.Where(s => s.IsSolved).Select(s => $"第{s.StepIndex}步:{s.GoalTitle}").ToList();
        var stageProgress = Steps.Select(s => $"阶段{s.StepIndex}:{(s.IsSolved ? "已破" : $"{s.ProgressPercent}%")}").ToArray();
        return new
        {
            canPreventBeforeIgnite = !IsFullySolved,
            solvedSteps = $"{SolvedStepCount}/{TotalStepCount}",
            stageProgress,
            parallelHint = "前序独立维度可并行突破，无需死等单一顺序",
            completedMilestones = solvedNames.Count > 0 ? solvedNames : null,
            publicClues = DiscoveredClues.Count > 0 ? DiscoveredClues.TakeLast(6).ToArray() : null
        };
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
        if (disasterName.Contains("瘟疫", StringComparison.Ordinal))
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
                        SuggestedProfessions = $"{docJob}、{engJob}", VenueHint = "hospital",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "首剂抑制方案验证有效！最后一步需由社区/派系代表达成共识，全城协同分发隔离"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "促成全城协同防护与投放共识",
                        SecretMethodSummary = $"由{leadJob}联合医疗与各派代表沟通协调，停止恐慌争斗完成全城阻断部署",
                        SuggestedProfessions = $"{leadJob}、{docJob}", VenueHint = "center",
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
                        SuggestedProfessions = engJob, VenueHint = "center",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "中立信号已连通外交热线！最后需各方领袖停止内斗，联名发起和平谈判声明"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "达成跨派系停火协议并外交和谈",
                        SecretMethodSummary = $"由{leadJob}与各方代表达成停火和平共识，通过中立热线完成停火外交谈判",
                        SuggestedProfessions = $"{leadJob}、外交协调者", VenueHint = "center",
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
                        SuggestedProfessions = engJob, VenueHint = "center",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "应答器已就绪，但全城混乱动武会触发误判敌意，需促成全城克制并发送和平外交信号"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "全城克制静默完成星际外交对话",
                        SecretMethodSummary = $"由{leadJob}协调各方停止骚乱，协同发射和平应答完成星际和谈",
                        SuggestedProfessions = $"{leadJob}、{engJob}", VenueHint = "center",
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
                        SuggestedProfessions = $"{docJob}、{engJob}", VenueHint = "hospital",
                        RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                        UnlockClueOnComplete = "阻断剂研制成功！最后需要全城协作有序配合筛查与隔离封控零号源头"
                    },
                    new()
                    {
                        StepIndex = 3, GoalTitle = "全城协同封控零号源头消除尸潮",
                        SecretMethodSummary = $"由{leadJob}联合警医与各阵营停止内耗，完成零号源头精准清零与防护",
                        SuggestedProfessions = $"{leadJob}、{docJob}", VenueHint = "center",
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
                    SuggestedProfessions = engJob, VenueHint = "center",
                    RequiresCollaboration = true, RequiresToolOrResearch = true, RequiresDiplomacy = false,
                    UnlockClueOnComplete = "隐患主阀已初步降压！最后需要全城协作开辟防火隔离带并熄灭明火隐患"
                },
                new()
                {
                    StepIndex = 3, GoalTitle = "全城协同断电泄压与清理隔离带",
                    SecretMethodSummary = $"由{leadJob}联合各派系放下抢粮内斗，统一协调完成防火隔离与安全断电",
                    SuggestedProfessions = $"{leadJob}、{engJob}", VenueHint = "center",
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
