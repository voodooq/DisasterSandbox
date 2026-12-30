using Core.Simulation.Agents;
using Core.Simulation.Crises;

namespace Core.Simulation.World;

/// <summary>
/// 城郊固定停机坪应急直升机运行状态（每局仅 1 架次，8 座）
/// </summary>
public enum EvacAircraftState : byte
{
    StandbyRefueling = 0, // 待补给燃油 / 待检修（油量 < 100% 或未检修，严禁任何人先坐进去）
    ReadyBoarding = 1,    // 油满且检修就绪，等待满员 8/8 或临爆(<=4h)/险情触发起飞
    WarmingUp = 2,        // 引擎预热 1.2h 倒计时中（仍允许未满员普通市民赶来登机）
    Departed = 3,         // 已起飞脱离受灾城市，停机坪永久清空
    Destroyed = 4         // 起飞前遭极端打击/重灾损毁报废，舱内乘客被迫负伤下机
}

/// <summary>
/// 城郊固定停机坪与 8 座应急直升机实体：
/// - 彻底取代旧的四边自由跨线脱离，成为唯一可彻底离开受灾城市的固定特殊载具枢纽；
/// - 具备稀缺核载（8 座）、默认 T-5.0h（低进度局 T-6.5h 动态预警）开放窗口、强制先完成检修并加满 100% 燃油后才可登机、防早期 1 人误飞护栏与极端打击损毁迫降；
/// - 零代码硬禁令：不再强制禁止 KOL 或专家登机，仅在上下文客观提示其职责与起飞门槛，去留 100% 交由 AI 性格自主博弈！
/// </summary>
public sealed class EvacuationHelipad
{
    public const int DefaultCapacity = 8;
    public const float DefaultInitialFuelPercent = 35f;
    public const float DefaultWarmupHours = 1.2f;
    public const float EarlyLaunchCountdownThresholdHours = 4.0f;
    public const float BoardingWindowCountdownHours = 5.0f;
    public const float EarlyWarningCountdownHours = 6.5f;
    public const float EarlyWarningProgressThreshold = 0.60f;

    public float X { get; init; }
    public float Z { get; init; }
    public float BaseY { get; init; }
    public int Capacity { get; init; } = DefaultCapacity;

    public float FuelPercent { get; set; } = DefaultInitialFuelPercent;
    public bool IsInspected { get; set; }
    public float Integrity { get; set; } = 1.0f;
    public float WarmupRequiredHours { get; set; } = DefaultWarmupHours;
    public float WarmupElapsedHours { get; set; }
    public EvacAircraftState State { get; set; } = EvacAircraftState.StandbyRefueling;

    /// <summary>
    /// 当前已在机舱内等待起飞的乘客 NPC ID（上限 8 人）
    /// </summary>
    public List<int> BoardedNpcIds { get; } = new(DefaultCapacity);

    /// <summary>
    /// 本架次最终成功乘机脱离城市的乘客 NPC ID
    /// </summary>
    public List<int> DepartedNpcIds { get; } = new(DefaultCapacity);

    /// <summary>
    /// 为直升机加油或完成起飞前检修的功臣摘要
    /// </summary>
    public List<string> Contributors { get; } = new(8);

    /// <summary>
    /// 记录每位 NPC 上次为停机坪加油的模拟时间（防同帧刷满，支持多人协作增量加油）
    /// </summary>
    public Dictionary<int, float> LastRefuelSimHourByNpc { get; } = new();

    /// <summary>
    /// 停机坪自发抢修与抢座窗口是否已开启播报
    /// </summary>
    public bool FinalWindowAnnounced { get; set; }

    public bool IsOperational => State is EvacAircraftState.StandbyRefueling or EvacAircraftState.ReadyBoarding or EvacAircraftState.WarmingUp;
    public bool IsFuelAndCheckReady => FuelPercent >= 99.9f && IsInspected;
    public int SeatsRemaining => IsOperational ? Math.Max(0, Capacity - BoardedNpcIds.Count) : 0;

    /// <summary>
    /// 动态判断停机坪开放窗口是否已打开：
    /// 默认 T-5.0h 开放；若 T-6.5h 时危机综合进度仍低于 60%（全破希望渺茫），提前打开备降整备窗口！
    /// </summary>
    public static bool IsWindowOpen(float remainingCountdownHours, float crisisOverallProgressRatio)
    {
        if (remainingCountdownHours <= BoardingWindowCountdownHours) return true;
        return remainingCountdownHours <= EarlyWarningCountdownHours && crisisOverallProgressRatio < EarlyWarningProgressThreshold;
    }

    /// <summary>
    /// 已彻底移除灾前/灾爆登机硬禁令：任何人均可按自身性格自主决定留城担当或前往抢修抢座；
    /// 保留本方法仅用于输出客观的「职责提醒文本」（IsRestrictedFromBoarding 恒返回 false）。
    /// </summary>
    public static bool IsRestrictedFromBoarding(NPCAgent a, bool crisisStillActive, out string reason)
    {
        reason = string.Empty;
        return false;
    }

    /// <summary>
    /// 生成仅供 AI 自我权衡的客观职责提示（非硬禁令，去留 100% 由 AI 决定）
    /// </summary>
    public static string GetObjectiveDutyReminder(NPCAgent a, bool crisisStillActive)
    {
        if (!crisisStillActive) return string.Empty;
        if (a.IsKol)
            return "你是正式KOL领袖，留城可继续统筹破局与保护追随者，但若判断无望也可自决去留";
        if (a.CrisisContributionsCount > 0)
            return "你是已推进危机破解的核心功臣，留城有望继续攻克难题，但去留完全由你自决";
        if (a.KnownClues.Count >= 3 && CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation))
            return "你掌握多条线索且具备专业背景，留城有助于破局，但去留完全由你自决";
        return string.Empty;
    }

    /// <summary>
    /// 判断市民是否具备快速专业机械/机动检修能力（持有对应工具或具备工程/交通/维修/退伍等职业背景）
    /// </summary>
    public static bool CanInspectAircraft(NPCAgent a)
    {
        bool hasTechTool = a.EquippedTool != null && a.EquippedTool.Durability > 0.05f
            && (a.EquippedTool.MobilityUtility >= 0.35f
                || a.EquippedTool.Name.Contains("油", StringComparison.Ordinal)
                || a.EquippedTool.Name.Contains("修", StringComparison.Ordinal)
                || a.EquippedTool.Name.Contains("电", StringComparison.Ordinal)
                || a.EquippedTool.Name.Contains("扳手", StringComparison.Ordinal)
                || a.EquippedTool.Name.Contains("钳", StringComparison.Ordinal));
        if (hasTechTool) return true;

        return a.Role is AgentRole.Engineer or AgentRole.Police
            || a.Occupation.Contains("工", StringComparison.Ordinal)
            || a.Occupation.Contains("修", StringComparison.Ordinal)
            || a.Occupation.Contains("车", StringComparison.Ordinal)
            || a.Occupation.Contains("退", StringComparison.Ordinal)
            || a.Occupation.Contains("电", StringComparison.Ordinal);
    }

    public string GetShortHudLabel()
    {
        return State switch
        {
            EvacAircraftState.Departed      => $"🚁 已起飞({DepartedNpcIds.Count}人)",
            EvacAircraftState.Destroyed     => "🚁 坠毁报废",
            EvacAircraftState.WarmingUp     => $"🚁 预热({BoardedNpcIds.Count}/{Capacity}·剩{MathF.Max(0f, WarmupRequiredHours - WarmupElapsedHours):F1}h)",
            EvacAircraftState.ReadyBoarding => $"🚁 待飞({BoardedNpcIds.Count}/{Capacity}·油满✓)",
            _                               => $"🚁 机坪({BoardedNpcIds.Count}/{Capacity}·油{FuelPercent:F0}%{(IsInspected ? "✓" : "待检")})"
        };
    }

    /// <summary>
    /// 为 AI 构建客观中性的停机坪情报：
    /// 明确同步动态开放窗口、储油泵加油与检修状态（须先检毕并加满 100% 油方可登机），以及非强制的客观职责提醒。
    /// </summary>
    public object BuildBriefForAi(float remainingCountdownHours, NPCAgent? viewer = null, bool crisisStillActive = true, float crisisProgressRatio = 0f)
    {
        bool finalWindowOpen = IsWindowOpen(remainingCountdownHours, crisisProgressRatio) || remainingCountdownHours <= 0f;
        string dutyReminder = viewer != null ? GetObjectiveDutyReminder(viewer, crisisStillActive) : string.Empty;
        bool canBoardNow = IsOperational && IsFuelAndCheckReady && SeatsRemaining > 0;

        string status = State switch
        {
            EvacAircraftState.Departed  => $"直升机已载{DepartedNpcIds.Count}人飞走，停机坪已空",
            EvacAircraftState.Destroyed => "直升机已损毁报废",
            EvacAircraftState.WarmingUp => $"引擎预热中(剩{MathF.Max(0f, WarmupRequiredHours - WarmupElapsedHours):F1}h，余{SeatsRemaining}座)",
            EvacAircraftState.ReadyBoarding => $"油满检毕！8座先到先得(余{SeatsRemaining}座，满员或临爆<=4h起飞)",
            _ => $"当前油{FuelPercent:F0}%、{(IsInspected ? "已检修" : "尚未检修")}，可用停机坪储油泵加油(不扣个人口粮)，满100%并检毕后即可登机(仅{Capacity}座)"
        };

        return new
        {
            landmark = "helipad",
            pos = new[] { MathF.Round(X, 0), MathF.Round(Z, 0) },
            state = State.ToString(),
            seats = $"{BoardedNpcIds.Count}/{Capacity}",
            fuel = $"{FuelPercent:F0}%",
            inspected = IsInspected,
            readyToBoard = IsFuelAndCheckReady,
            finalWindowOpen,
            hp = $"{Integrity * 100f:F0}%",
            canIEnterAircraft = true,
            dutyNote = string.IsNullOrWhiteSpace(dutyReminder) ? null : dutyReminder,
            canBoardNow,
            note = status
        };
    }
}
