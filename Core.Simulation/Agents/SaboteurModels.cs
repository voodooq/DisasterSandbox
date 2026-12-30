using System.Text;

namespace Core.Simulation.Agents;

/// <summary>
/// 第二期「暗流」隐藏破坏者（内奸）模式开关配置（默认关闭，纯净协作）
/// </summary>
public enum SaboteurMode : byte
{
    Off = 0,            // 关闭（纯净协作演化 · 默认）
    RandomOneToTwo = 1, // 随机 1~2 名隐藏破坏者
    FixedTwo = 2        // 固定 2 名隐藏破坏者
}

/// <summary>
/// 隐藏破坏者的三类核心心理动机（严禁泄露至任何他人 Prompt！）
/// </summary>
public enum SaboteurMotive : byte
{
    None = 0,
    DoomsdayAcceleration = 1, // 末日加速派：执念或受雇让灾难按期爆发，暗中阻挠破局
    SelfishMonopoly = 2,      // 自私独占派：不信集体能破局，暗中夺工具/毁进度/抢停机坪与物资独活
    ParanoidDenier = 3        // 偏执否认派：坚信警报是阴谋，试图拆除“制造恐慌的装置”（灾爆目睹实灾后觉醒悔悟）
}

/// <summary>
/// 五种真实物理破坏动作（引擎层强制校验仅真实内奸可执行，且冷却 >= 2.0h）
/// </summary>
public enum SabotageKind : byte
{
    None = 0,
    PoisonClue = 1,        // 投放误导方向的假线索（每人整局上限 2 条，可被识破标 [已证伪]）
    SabotageProgress = 2,  // 暗毁当前进行中步骤进度 10%~15% 或延后最终部署 0.6~1.0h（绝不倒退已完成 100% 步骤）
    DamageTool = 3,        // 靠近持装备目标 <= 18m 内暗毁或夺取装备
    SabotageHelipad = 4,   // 靠近停机坪 <= 24m 偷放燃油 20%~30% 或撤销检修状态
    IgniteDistraction = 5  // 在非安全区点燃真实局部火点引开专家与制造混乱
}

/// <summary>
/// 由 AI 输出的 sabotageAction 结构体
/// </summary>
public readonly record struct SabotageActionOrder(
    SabotageKind Kind,
    int? TargetNpcId,
    string FakeClue,
    string Reason);

/// <summary>
/// 暗流破坏事件留档（终局「暗流真相揭晓」与黑匣子日志专用）
/// </summary>
public sealed record SabotageEventRecord(
    float SimHour,
    int ActorId,
    string ActorName,
    SabotageKind Kind,
    string TargetSummary,
    string PublicTraceNote,
    bool Witnessed,
    int WitnessCount);

/// <summary>
/// 社区公开质询与公决驱逐留档（包含准确抓获与误判冤枉记录）
/// </summary>
public sealed record AccusationRecord(
    float SimHour,
    int AccuserId,
    string AccuserName,
    int TargetId,
    string TargetName,
    string Reason,
    int SupportVotes,
    bool Expelled,
    bool TargetWasRealSaboteur);

/// <summary>
/// 内奸投放的假线索追踪条目（支持裁判识破或内奸被驱逐后标注 [已证伪] 并从有效线索降权）
/// </summary>
public sealed class PoisonedClueRecord
{
    public string ClueText { get; init; } = string.Empty;
    public int AuthorNpcId { get; init; }
    public float SimHour { get; init; }
    public bool IsDiscredited { get; set; }
}

/// <summary>
/// 「暗流」隐藏破坏者辅助方法：解析、动机伪装提示、防 35B 笨蛋内奸当众自爆口误检测
/// </summary>
public static class SaboteurHelper
{
    public const float SabotageCooldownHours = 2.0f;
    public const float AccuseCooldownHours = 2.0f;
    public const int MaxPoisonCluesPerSaboteur = 2;
    public const int ExpulsionVoteThreshold = 3;
    public const int KolAccuseVoteWeight = 2;

    public static SabotageKind ParseKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SabotageKind.None;
        return raw.Trim().ToLowerInvariant() switch
        {
            "poison_clue" or "poisonclue" => SabotageKind.PoisonClue,
            "sabotage_progress" or "sabotageprogress" => SabotageKind.SabotageProgress,
            "damage_tool" or "damagetool" => SabotageKind.DamageTool,
            "sabotage_helipad" or "sabotagehelipad" => SabotageKind.SabotageHelipad,
            "ignite_distraction" or "ignitedistraction" => SabotageKind.IgniteDistraction,
            _ => SabotageKind.None
        };
    }

    public static string GetMotiveLabel(SaboteurMotive motive) => motive switch
    {
        SaboteurMotive.DoomsdayAcceleration => "末日加速派",
        SaboteurMotive.SelfishMonopoly => "自私独占派",
        SaboteurMotive.ParanoidDenier => "偏执否认派",
        _ => "普通市民"
    };

    public static string GetKindLabel(SabotageKind kind) => kind switch
    {
        SabotageKind.PoisonClue => "投放假线索",
        SabotageKind.SabotageProgress => "暗毁破局进度",
        SabotageKind.DamageTool => "暗毁/夺取装备",
        SabotageKind.SabotageHelipad => "破坏停机坪",
        SabotageKind.IgniteDistraction => "纵火制造混乱",
        _ => "无"
    };

    /// <summary>
    /// 仅为内奸本人构建隔离的 secretAgenda 上下文（严禁注入任何他人 Prompt！），
    /// 硬性要求 reason 写内心真实动机、speech 必须用合理借口伪装，避免笨蛋内奸当众自爆。
    /// </summary>
    public static object BuildPrivateSecretAgenda(
        NPCAgent saboteur,
        float currentSimHour,
        float remainingCountdownHours,
        bool hasActiveStepOrDeployment)
    {
        string motiveDesc = saboteur.HiddenMotive switch
        {
            SaboteurMotive.DoomsdayAcceleration => "你是隐藏的【末日加速派】：你暗中希望灾难按期降临，可择机投放假线索、暗毁正在推进的阶段或纵火牵制专家，但务必保护好自己不被抓捕！",
            SaboteurMotive.SelfishMonopoly => "你是隐藏的【自私独占派】：你不相信集体能化解危机，只顾抢夺工具、囤粮或延缓他人抢占停机坪以独占生路；若形势所迫也可伪装合作自保。",
            SaboteurMotive.ParanoidDenier => "你是隐藏的【偏执否认派】：你坚信所谓末日警报是群体恐慌骗局，试图拆毁所谓“制造恐慌的仪器与方案”来让城市恢复常态。",
            _ => string.Empty
        };

        float coolRemain = MathF.Max(0f, SabotageCooldownHours - (currentSimHour - saboteur.LastSabotageSimHour));
        bool readyNow = coolRemain <= 0.05f;
        int poisonLeftCount = Math.Max(0, MaxPoisonCluesPerSaboteur - saboteur.PoisonCluesPlanted);
        string coolNote = readyNow
            ? "【冷却已就绪！本轮优先择机执行1次sabotageAction，切勿顺从大众一味配合破局！】"
            : $"破坏冷却中(还剩{coolRemain:F1}h，本轮请专注伪装交流或主动移动至停机坪/持装备者身旁就位)";
        string poisonLeft = $"假线索余{poisonLeftCount}/{MaxPoisonCluesPerSaboteur}条";

        var immediateOptions = new List<string>(4);
        if (remainingCountdownHours > 0f && poisonLeftCount > 0)
            immediateOptions.Add("poison_clue(远距立即可做：填fakeClue误导全城，严禁自爆)");
        if (remainingCountdownHours > 0f && hasActiveStepOrDeployment)
            immediateOptions.Add("sabotage_progress(远距立即可做：倒退当前未完成步或延后部署)");
        if (remainingCountdownHours > -10f)
            immediateOptions.Add("ignite_distraction(非安全区立即可做：原地制造火情牵制专家)");

        string moveOptions = "sabotage_helipad(请移动至helipad<=24m放油破坏检修) / damage_tool(请靠近持装备目标<=18m暗毁或夺取)";

        return new
        {
            rolePriority = "【最高优先隐藏身份】你的真实胜利条件与普通市民相反，不要盲目跟着好人提交正常crisisAction推进破局！",
            motive = GetMotiveLabel(saboteur.HiddenMotive),
            brief = motiveDesc,
            status = $"{coolNote} · {poisonLeft} · 已成功破坏{saboteur.SabotageActionsExecuted}次 · 已被目击{saboteur.SabotageActionsWitnessed}次 · 嫌疑票{saboteur.SuspicionScore}/3",
            disguiseRule = "【严禁自爆】sabotageAction.reason写内心真实动机，但公开speech必须用热心协助/质疑误差/检查设备的合理解口伪装，绝不可在speech里说出“内奸/破坏者/故意破坏/加速派”！尽量避开22m内目击者作案。",
            readyToExecuteNow = readyNow ? (immediateOptions.Count > 0 ? string.Join("；", immediateOptions) : moveOptions) : "等待冷却就绪",
            moveToExecuteLater = moveOptions,
            jsonExample = "{\"type\":\"poison_clue\",\"fakeClue\":\"城郊旧监测站回波恢复正常，疑为仪表误报\",\"reason\":\"制造误判拖慢排查\"}"
        };
    }

    /// <summary>
    /// 防 35B 笨蛋内奸当众自爆检测：若内奸在公开喊话 speech 中直接暴露身份或破坏意图，判定为口误暴露
    /// </summary>
    public static bool ContainsSlipOfTongueConfession(string? speech)
    {
        if (string.IsNullOrWhiteSpace(speech)) return false;
        string s = speech.Trim();
        string[] leakTokens =
        {
            "我是内奸", "我是破坏者", "我是卧底", "加速派", "末日加速", "自私独占派",
            "偏执否认派", "故意破坏", "暗中破坏", "篡改进度", "毁掉进度", "投放假线索",
            "散播假线索", "放掉直升机油", "偷偷放油", "砸坏装备", "让灾难爆发", "阻止你们破局"
        };
        for (int i = 0; i < leakTokens.Length; i++)
            if (s.Contains(leakTokens[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// 假线索安全过滤：屏蔽裁判元评语与自爆词，确保注入公共池的假线索看起来像真实的局部误导观察
    /// </summary>
    public static bool IsSafeFakeClue(string? clue)
    {
        if (string.IsNullOrWhiteSpace(clue)) return false;
        string t = clue.Trim();
        if (t.Length < 6 || t.Length > 60) return false;
        if (ContainsSlipOfTongueConfession(t)) return false;
        string[] forbidden = { "假线索", "伪造", "sabotage", "secretAgenda", "actor", "progressDelta", "裁判" };
        for (int i = 0; i < forbidden.Length; i++)
            if (t.Contains(forbidden[i], StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }
}
