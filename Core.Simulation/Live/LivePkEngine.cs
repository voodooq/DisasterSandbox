using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Simulation.Agents;
using Core.Simulation.Broadcast;
using Core.Simulation.World;

namespace Core.Simulation.Live;

public enum LiveSide : byte
{
    Blue = 0, // 人类守护
    Red = 1   // 暗流天灾
}

public enum LiveGiftTier : byte
{
    Small = 0,
    Medium = 1,
    High = 2,
    Title = 3
}

public enum LiveCommandKind : byte
{
    Invalid = 0,
    CheerBlue = 1,
    CheerRed = 2,
    InspectSuspect = 3, // #查1 ~ #查6 / c1 ~ c6
    VoteCamera = 4,     // 7 / 8 / 9
    Gift = 5,
    Control = 6,
    VotePovArchetype = 7, // #角1 ~ #角6 / p1 ~ p6（局间投票决定下局 POV 主角原型）
    DestinyAlive = 8,     // #活（免费 L0 宿命竞猜：赌初代主角存活）
    DestinyRelay = 9      // #传火（免费 L0 宿命竞猜：赌本局至少阵亡传火 1 次）
}

public enum LiveClashKind : byte
{
    None = 0,
    RedThunderstormLock = 1, // 12s 红方雷暴锁定停机坪，蓝方可撑开护盾拦截
    BlueSkyEyeSearch = 2     // 10s 蓝方天眼搜查，红方可用暗流迷雾掐断
}

public sealed record ParsedLiveCommand(
    LiveCommandKind Kind,
    int SlotOrCamNumber = 0,
    LiveSide Side = LiveSide.Blue,
    LiveGiftTier GiftTier = LiveGiftTier.Small,
    string ControlAction = "");

public sealed class LiveGiftRuleEntry
{
    public float CooldownSec { get; set; } = 30f;
    public int MaxPerRun { get; set; } = 99;
    public float FoodBoostDays { get; set; } = 1.5f;
    public float FuelDeltaPct { get; set; } = 8f;
    public float ClashDurationSec { get; set; } = 12f;
}

public sealed class LivePkRules
{
    public float TugWindowSec { get; set; } = 60f;
    public float SkyEyeDurationSec { get; set; } = 10f;
    public float ThunderstormClashDurationSec { get; set; } = 12f;
    public int MaxConversionsPerRun { get; set; } = 1;
    public int MaxSponsoredTitlesPerRun { get; set; } = 4; // 单阵营冠名上限（蓝/红各自独立计算）
    public int MaxMysteryRevotes { get; set; } = 1;

    public LiveGiftRuleEntry SmallBlue { get; set; } = new() { CooldownSec = 30f, MaxPerRun = 99, FoodBoostDays = 1.5f, FuelDeltaPct = 8f };
    public LiveGiftRuleEntry SmallRed { get; set; } = new() { CooldownSec = 30f, MaxPerRun = 99, FuelDeltaPct = -8f };
    public LiveGiftRuleEntry MediumBlue { get; set; } = new() { CooldownSec = 90f, MaxPerRun = 20 };
    public LiveGiftRuleEntry MediumRed { get; set; } = new() { CooldownSec = 90f, MaxPerRun = 20 };
    public LiveGiftRuleEntry HighBlue { get; set; } = new() { CooldownSec = 180f, MaxPerRun = 6, ClashDurationSec = 10f };
    public LiveGiftRuleEntry HighRed { get; set; } = new() { CooldownSec = 180f, MaxPerRun = 6, ClashDurationSec = 12f };
    public LiveGiftRuleEntry TitleGrant { get; set; } = new() { CooldownSec = 15f, MaxPerRun = 4 };

    public static LivePkRules LoadOrDefault(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new LivePkRules();
        try
        {
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<LivePkRules>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return parsed ?? new LivePkRules();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new LivePkRules();
        }
    }
}

public sealed record LiveActionResult(
    bool Accepted,
    string Code,
    string PublicMessage,
    int TargetNpcId = -1,
    LiveSide Side = LiveSide.Blue,
    LiveGiftTier? GiftTier = null,
    bool TriggerP0ZeroCost = false,
    bool CutCameraCloseup = false,
    bool RevealedSkyEye = false);

public sealed record DetectiveRankEntry(
    string MaskedNickname,
    int SlotNumber,
    string TargetName,
    double LockTimeSec);

public sealed record LivePkHudSnapshot(
    bool IsLiveActive,
    float TugBlueRatio,
    int TugBlueVotes,
    int TugRedVotes,
    float TugRemainSec,
    bool MysteryLocked,
    string MysteryLockReason,
    IReadOnlyList<int> MysterySlotVotes,
    LiveClashKind ActiveClash,
    float ActiveClashRemainSec,
    string ActiveClashBanner,
    bool SkyEyeActive,
    float SkyEyeRemainSec,
    int SponsoredCount,
    int ConversionsUsed,
    int BlueSponsoredCount = 0,
    int RedSponsoredCount = 0,
    int CamHelipadVotes = 0,
    int CamLeaderVotes = 0,
    int CamSuspectVotes = 0,
    bool DestinyGuessActive = false,
    bool DestinyLocked = false,
    string DestinyLockReason = "",
    int DestinyAliveVotes = 0,
    int DestinyRelayVotes = 0,
    string DestinyWinnerLabel = "");

/// <summary>
/// P3 红蓝互动 PK、60s 民意拔河、#查1~#查6 锁票制与 12s 神迹拦截对冲核心引擎（零 Godot 依赖）：
/// - 严守白名单枚举口令与预设礼物 ID，零自由文本上屏或进 LLM Prompt；
/// - 所有观众昵称经过白名单清洗与敏感词降级为 神秘观察者#xxxx；
/// - 每档礼物带全局冷却与单局封顶，绝不允许一键秒杀全城或直接判胜；
/// - 打赏触发的目标 NPC 记忆注入与 P0 零扣时 3s 活人回应。
/// </summary>
public sealed class LivePkEngine
{
    private static readonly string[] BlockedNickWords =
    {
        "赌博", "博彩", "下注", "押注", "开奖", "代充", "刷单", "色情", "黄网", "裸聊",
        "毒品", "冰毒", "自杀", "枪支", "炸药", "法轮", "vpn", "翻墙", "微信", "加我"
    };

    private sealed class MysteryBallot
    {
        public string MaskedNick = string.Empty;
        public int SlotNumber;
        public int ChangesUsed;
        public double SubmittedAtSec;
    }

    public LivePkRules Rules { get; private set; }
    public bool HasAnyLiveEvent { get; private set; }

    private readonly Dictionary<string, MysteryBallot> _mysteryVotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly int[] _mysterySlotCounts = new int[6];
    private readonly Dictionary<(LiveSide Side, LiveGiftTier Tier), double> _lastGiftAtSec = new();
    private readonly Dictionary<(LiveSide Side, LiveGiftTier Tier), int> _giftUsedCount = new();

    private double _clockSec;
    private double _tugWindowStartSec;
    private int _tugBlueVotes;
    private int _tugRedVotes;
    private bool _mysteryLocked;
    private string _mysteryLockReason = string.Empty;

    private LiveClashKind _activeClash = LiveClashKind.None;
    private double _clashEndsAtSec;
    private string _activeClashBanner = string.Empty;
    private string _clashActorNick = string.Empty;

    private double _skyEyeEndsAtSec;
    private int _conversionsUsed;
    private int _blueSponsoredCount;
    private int _redSponsoredCount;

    public bool IsMysteryLocked => _mysteryLocked;
    public bool IsSkyEyeActive => _skyEyeEndsAtSec > _clockSec;
    public LiveClashKind ActiveClash => _activeClash;
    public int ConversionsUsed => _conversionsUsed;

    /// <summary>
    /// L1 付费有界环境事件开关（默认 false：冷启动期仅开放 L0 免费观赏与投票，待 v1.6 试播数据后再开阀；永久禁止 L2 改判定/控 NPC！）
    /// </summary>
    public bool EnableL1EnvironmentalEvents { get; set; } = false;

    private readonly Dictionary<string, int> _crossRunDetectiveWins = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _intermissionVotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _povArchetypeVotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _destinyVotes = new(StringComparer.OrdinalIgnoreCase); // true = #活, false = #传火
    private bool _destinyLocked;
    private string _destinyLockReason = string.Empty;
    private bool _destinyActive;
    private string _destinyWinnerLabel = string.Empty;

    /// <summary>
    /// 判断是否处于收官/计票敏感锁定窗口（终局冲刺 <= 2.0h 或最终物理部署期锁定 L1 环境事件）
    /// </summary>
    public static bool IsInL1SensitiveLockWindow(SimulationEngine engine)
        => (engine.RemainingCountdownHours > 0f && engine.RemainingCountdownHours <= 2.0f)
           || engine.CrisisPlan?.FinalDeploymentActive == true;

    /// <summary>
    /// 局间 20s 免费投票选下局灾种/模式（仅允许白名单选项，绝不注入 Prompt）
    /// </summary>
    public bool SubmitIntermissionVote(string viewerId, string? optionKey)
    {
        if (string.IsNullOrWhiteSpace(viewerId) || string.IsNullOrWhiteSpace(optionKey)) return false;
        string normalized = optionKey.Trim().ToLowerInvariant() switch
        {
            "natural" or "自然" => "natural",
            "kaiju" or "怪兽" => "kaiju",
            "safe" or "broadcast_safe" or "安全" => "broadcast_safe",
            "mixed" or "混合" => "mixed",
            "saboteur" or "内奸" => "saboteur_on",
            _ => string.Empty
        };
        if (normalized.Length == 0) return false;
        _intermissionVotes[viewerId.Trim()] = normalized;
        return true;
    }

    public string ResolveWinningIntermissionOption(string defaultOption = "broadcast_safe")
    {
        if (_intermissionVotes.Count == 0) return defaultOption;
        var winner = _intermissionVotes.Values
            .GroupBy(v => v, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .First().Key;
        return winner;
    }

    public void ClearIntermissionVotes() => _intermissionVotes.Clear();

    /// <summary>
    /// 局间 20s 免费白名单投票决定下局 POV 主角性格原型（#角1~#角6 / p1~p6）
    /// </summary>
    public bool SubmitPovArchetypeVote(string viewerId, int slot)
    {
        if (string.IsNullOrWhiteSpace(viewerId) || slot < 1 || slot > 6) return false;
        _povArchetypeVotes[viewerId.Trim()] = slot;
        return true;
    }

    public Narrative.ProtagonistArchetype ResolveWinningPovArchetype(Narrative.ProtagonistArchetype fallback = Narrative.ProtagonistArchetype.None)
    {
        if (_povArchetypeVotes.Count == 0) return fallback;
        int winSlot = _povArchetypeVotes.Values
            .GroupBy(v => v)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .First().Key;
        var resolved = Narrative.ProtagonistArchetypeSpec.FromVoteSlot(winSlot);
        return resolved != Narrative.ProtagonistArchetype.None ? resolved : fallback;
    }

    public void ClearPovArchetypeVotes() => _povArchetypeVotes.Clear();

    public void RecordCrossRunDetectiveHit(string maskedNickname, int bonus = 1)
    {
        if (string.IsNullOrWhiteSpace(maskedNickname) || bonus <= 0) return;
        _crossRunDetectiveWins.TryGetValue(maskedNickname, out int prev);
        _crossRunDetectiveWins[maskedNickname] = prev + bonus;
    }

    public List<(string MaskedNickname, int Score)> GetCrossRunDetectiveLeaderboard(int topN = 5)
        => _crossRunDetectiveWins
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(Math.Max(1, topN))
            .Select(kv => (kv.Key, kv.Value))
            .ToList();

    public bool SaveDetectiveLeaderboard(string filePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_crossRunDetectiveWins, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(filePath, json, Encoding.UTF8);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public bool LoadDetectiveLeaderboard(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
            var data = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(filePath, Encoding.UTF8));
            if (data == null) return false;
            _crossRunDetectiveWins.Clear();
            foreach (var kv in data)
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
                    _crossRunDetectiveWins[kv.Key] = kv.Value;
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }
    public int BlueSponsoredCount => _blueSponsoredCount;
    public int RedSponsoredCount => _redSponsoredCount;
    public int SponsoredCount => _blueSponsoredCount + _redSponsoredCount;

    public LivePkEngine(LivePkRules? rules = null)
    {
        Rules = rules ?? new LivePkRules();
    }

    public void ReloadRules(string? filePath)
    {
        Rules = LivePkRules.LoadOrDefault(filePath);
    }

    public void ResetForNewRun()
    {
        _mysteryVotes.Clear();
        Array.Clear(_mysterySlotCounts, 0, _mysterySlotCounts.Length);
        _lastGiftAtSec.Clear();
        _giftUsedCount.Clear();
        _clockSec = 0;
        _tugWindowStartSec = 0;
        _tugBlueVotes = 0;
        _tugRedVotes = 0;
        _mysteryLocked = false;
        _mysteryLockReason = string.Empty;
        _activeClash = LiveClashKind.None;
        _clashEndsAtSec = 0;
        _activeClashBanner = string.Empty;
        _clashActorNick = string.Empty;
        _skyEyeEndsAtSec = 0;
        _conversionsUsed = 0;
        _blueSponsoredCount = 0;
        _redSponsoredCount = 0;
        _destinyVotes.Clear();
        _destinyLocked = false;
        _destinyLockReason = string.Empty;
        _destinyActive = false;
        _destinyWinnerLabel = string.Empty;
        HasAnyLiveEvent = false;
    }

    /// <summary>
    /// 严格白名单口令解析（拒收任何自由文本及“押注/#猜”敏感指令）
    /// </summary>
    public static ParsedLiveCommand ParseCommand(string? rawCmd)
    {
        if (string.IsNullOrWhiteSpace(rawCmd))
            return new ParsedLiveCommand(LiveCommandKind.Invalid);

        string c = rawCmd.Trim();
        if (c.Length > 16)
            return new ParsedLiveCommand(LiveCommandKind.Invalid);

        string lower = c.ToLowerInvariant();
        if (c is "#蓝" or "蓝" or "1")
            return new ParsedLiveCommand(LiveCommandKind.CheerBlue, Side: LiveSide.Blue);
        if (c is "#红" or "红" or "2")
            return new ParsedLiveCommand(LiveCommandKind.CheerRed, Side: LiveSide.Red);

        if (c is "7" or "8" or "9")
            return new ParsedLiveCommand(LiveCommandKind.VoteCamera, SlotOrCamNumber: c[0] - '0');

        // 仅允许 #查1~#查6 或 c1~c6，严禁 #猜
        if (c.Length == 3 && c.StartsWith("#查", StringComparison.Ordinal) && c[2] >= '1' && c[2] <= '6')
            return new ParsedLiveCommand(LiveCommandKind.InspectSuspect, SlotOrCamNumber: c[2] - '0');
        if (lower.Length == 2 && lower[0] == 'c' && lower[1] >= '1' && lower[1] <= '6')
            return new ParsedLiveCommand(LiveCommandKind.InspectSuspect, SlotOrCamNumber: lower[1] - '0');

        // 局间选角白名单：#角1~#角6 或 p1~p6
        if (c.Length == 3 && c.StartsWith("#角", StringComparison.Ordinal) && c[2] >= '1' && c[2] <= '6')
            return new ParsedLiveCommand(LiveCommandKind.VotePovArchetype, SlotOrCamNumber: c[2] - '0');
        if (lower.Length == 2 && lower[0] == 'p' && lower[1] >= '1' && lower[1] <= '6')
            return new ParsedLiveCommand(LiveCommandKind.VotePovArchetype, SlotOrCamNumber: lower[1] - '0');

        // 免费 L0 宿命竞猜白名单：#活 / #传火（零物理干预）
        if (c is "#活" or "活")
            return new ParsedLiveCommand(LiveCommandKind.DestinyAlive);
        if (c is "#传火" or "传火")
            return new ParsedLiveCommand(LiveCommandKind.DestinyRelay);

        return new ParsedLiveCommand(LiveCommandKind.Invalid);
    }

    /// <summary>
    /// 观众昵称严格白名单清洗与脱敏（仅保留中文/英文/数字前 5 位 + *；敏感词降级为 神秘观察者#xxxx）
    /// </summary>
    public static string SanitizeViewerNickname(string? rawNickname, string? viewerId)
    {
        string seedId = string.IsNullOrWhiteSpace(viewerId) ? "anon" : viewerId.Trim();
        string hashCode = ComputeShortCode(seedId);
        if (string.IsNullOrWhiteSpace(rawNickname))
            return $"神秘观察者#{hashCode}";

        string trimmed = rawNickname.Trim();
        string lower = trimmed.ToLowerInvariant();
        for (int i = 0; i < BlockedNickWords.Length; i++)
        {
            if (lower.Contains(BlockedNickWords[i], StringComparison.OrdinalIgnoreCase))
                return $"神秘观察者#{hashCode}";
        }

        var clean = new StringBuilder(6);
        for (int i = 0; i < trimmed.Length && clean.Length < 5; i++)
        {
            char ch = trimmed[i];
            bool isCjk = ch >= '\u4E00' && ch <= '\u9FFF';
            bool isAsciiAlnum = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9');
            if (isCjk || isAsciiAlnum)
                clean.Append(ch);
        }

        if (clean.Length == 0)
            return $"神秘观察者#{hashCode}";
        return clean.Length >= 5 ? $"{clean}*" : $"{clean}**";
    }

    private static string ComputeShortCode(string s)
    {
        uint h = 2166136261u;
        for (int i = 0; i < s.Length; i++)
        {
            h ^= s[i];
            h *= 16777619u;
        }
        return (h % 10000u).ToString("D4");
    }

    public LiveActionResult SubmitFreeCommand(
        SimulationEngine engine,
        AutoDirector director,
        IReadOnlyList<BroadcastSuspectSlot> suspectSlots,
        string viewerId,
        string? rawNickname,
        string? rawCmd)
    {
        var parsed = ParseCommand(rawCmd);
        if (parsed.Kind == LiveCommandKind.Invalid)
            return new LiveActionResult(false, "rejected_cmd", "非白名单口令已忽略");

        string safeNick = SanitizeViewerNickname(rawNickname, viewerId);
        HasAnyLiveEvent = true;

        switch (parsed.Kind)
        {
            case LiveCommandKind.CheerBlue:
                _tugBlueVotes++;
                return new LiveActionResult(true, "cheer_blue", $"{safeNick} 为蓝方护城助威");

            case LiveCommandKind.CheerRed:
                _tugRedVotes++;
                return new LiveActionResult(true, "cheer_red", $"{safeNick} 为红方暗流助威");

            case LiveCommandKind.VoteCamera:
                var topic = parsed.SlotOrCamNumber switch
                {
                    7 => ViewerCameraVoteTopic.Helipad,
                    8 => ViewerCameraVoteTopic.Leader,
                    _ => ViewerCameraVoteTopic.Suspect
                };
                director.RecordViewerCameraVote(viewerId, topic);
                string camName = topic switch
                {
                    ViewerCameraVoteTopic.Helipad => "停机坪",
                    ViewerCameraVoteTopic.Leader => "领袖",
                    _ => "嫌疑焦点"
                };
                return new LiveActionResult(true, "vote_cam", $"{safeNick} 投票切镜：{camName}");

            case LiveCommandKind.InspectSuspect:
                return RecordMysteryBallot(engine, suspectSlots, viewerId, safeNick, parsed.SlotOrCamNumber);

            case LiveCommandKind.VotePovArchetype:
                SubmitPovArchetypeVote(viewerId, parsed.SlotOrCamNumber);
                var arch = Narrative.ProtagonistArchetypeSpec.FromVoteSlot(parsed.SlotOrCamNumber);
                string archName = Narrative.ProtagonistArchetypeSpec.Get(arch)?.DisplayName ?? $"角色#{parsed.SlotOrCamNumber}";
                return new LiveActionResult(true, "vote_pov", $"{safeNick} 投票下局主角：{archName}");

            case LiveCommandKind.DestinyAlive:
            case LiveCommandKind.DestinyRelay:
                return SubmitDestinyGuess(engine, viewerId, safeNick, betAlive: parsed.Kind == LiveCommandKind.DestinyAlive);

            default:
                return new LiveActionResult(false, "unsupported", "未支持的口令");
        }
    }

    private LiveActionResult RecordMysteryBallot(
        SimulationEngine engine,
        IReadOnlyList<BroadcastSuspectSlot> suspectSlots,
        string viewerId,
        string safeNick,
        int slotNumber)
    {
        if (engine.Config.SaboteurMode == SaboteurMode.Off || suspectSlots.Count == 0)
            return new LiveActionResult(false, "no_mystery", "本局未开启暗流模式");

        CheckAndApplyMysteryLock(engine);
        CheckAndApplyDestinyLock(engine);
        if (_mysteryLocked)
            return new LiveActionResult(false, "mystery_locked", $"嫌疑榜已锁票（{_mysteryLockReason}）");

        if (slotNumber < 1 || slotNumber > suspectSlots.Count)
            return new LiveActionResult(false, "bad_slot", "无效候选编号");

        if (_mysteryVotes.TryGetValue(viewerId, out var existing))
        {
            if (existing.SlotNumber == slotNumber)
                return new LiveActionResult(true, "mystery_same", $"{safeNick} 已锁定 #{slotNumber}");
            if (existing.ChangesUsed >= Rules.MaxMysteryRevotes)
                return new LiveActionResult(false, "mystery_limit", "每人每局最多改票 1 次");

            _mysterySlotCounts[existing.SlotNumber - 1] = Math.Max(0, _mysterySlotCounts[existing.SlotNumber - 1] - 1);
            existing.SlotNumber = slotNumber;
            existing.ChangesUsed++;
            existing.MaskedNick = safeNick;
            existing.SubmittedAtSec = _clockSec;
            _mysterySlotCounts[slotNumber - 1]++;
            return new LiveActionResult(true, "mystery_changed", $"{safeNick} 改投 #{slotNumber}");
        }

        _mysteryVotes[viewerId] = new MysteryBallot
        {
            MaskedNick = safeNick,
            SlotNumber = slotNumber,
            ChangesUsed = 0,
            SubmittedAtSec = _clockSec
        };
        _mysterySlotCounts[slotNumber - 1]++;
        return new LiveActionResult(true, "mystery_voted", $"{safeNick} 指认 #{slotNumber}");
    }

    public void CheckAndApplyMysteryLock(SimulationEngine engine)
    {
        if (_mysteryLocked || engine.Config.SaboteurMode == SaboteurMode.Off) return;
        if (engine.RemainingCountdownHours <= 0f)
        {
            _mysteryLocked = true;
            _mysteryLockReason = "灾爆时刻已到";
            return;
        }
        if (engine.Agents.Any(a => a.IsSaboteur && a.IsExposedOrExpelled))
        {
            _mysteryLocked = true;
            _mysteryLockReason = "首位内奸已驱逐";
            return;
        }
        if (engine.SabotageHistory.Any(s => s.PublicTraceNote.Contains("口误", StringComparison.Ordinal) || s.Witnessed))
        {
            _mysteryLocked = true;
            _mysteryLockReason = "已有明确破绽/口误自爆";
        }
    }

    public LiveActionResult SubmitDestinyGuess(SimulationEngine engine, string viewerId, string safeNick, bool betAlive)
    {
        if (engine.Torch.RequestedArchetype == Narrative.ProtagonistArchetype.None)
            return new LiveActionResult(false, "no_pov", "本局未开启 POV 主角模式");
        _destinyActive = true;
        CheckAndApplyDestinyLock(engine);
        if (_destinyLocked)
            return new LiveActionResult(false, "destiny_locked", $"宿命竞猜已封盘（{_destinyLockReason}）");
        _destinyVotes[viewerId.Trim()] = betAlive;
        return new LiveActionResult(true, betAlive ? "destiny_alive" : "destiny_relay", $"{safeNick} 竞猜：{(betAlive ? "#活" : "#传火")}");
    }

    public void CheckAndApplyDestinyLock(SimulationEngine engine)
    {
        if (engine.Torch.RequestedArchetype == Narrative.ProtagonistArchetype.None)
        {
            _destinyActive = false;
            return;
        }
        _destinyActive = true;
        if (_destinyLocked) return;
        if (engine.Torch.Relays.Count > 0)
        {
            _destinyLocked = true;
            _destinyLockReason = "主角已首次传火";
        }
        else if (engine.RemainingCountdownHours <= 6.0f)
        {
            _destinyLocked = true;
            _destinyLockReason = "已进入 T-6h 封盘线";
        }
    }

    public string ResolveDestinyWinner(SimulationEngine engine)
    {
        if (engine.Torch.RequestedArchetype == Narrative.ProtagonistArchetype.None)
            return string.Empty;
        bool relayed = engine.Torch.Relays.Count > 0;
        bool alive = engine.Torch.DidBearerSurvive(engine);
        int aliveVotes = _destinyVotes.Values.Count(v => v);
        int relayVotes = _destinyVotes.Values.Count(v => !v);
        int total = aliveVotes + relayVotes;
        string winTag = relayed ? "#传火 胜" : (alive ? "#活 胜" : "初代陨落无接棒");
        if (total == 0)
        {
            _destinyWinnerLabel = $"竞猜结果：{winTag}（本局无人下注）";
            return _destinyWinnerLabel;
        }
        int winnerCount = relayed ? relayVotes : (alive ? aliveVotes : 0);
        int pct = (int)MathF.Round(winnerCount * 100f / total);
        _destinyWinnerLabel = $"竞猜结果：{winTag} · {pct}% 观众猜中（{aliveVotes}活 / {relayVotes}传火）";
        return _destinyWinnerLabel;
    }

    /// <summary>
    /// 处理红蓝四档模拟/真实礼物与 12s 神迹拦截对冲
    /// </summary>
    public LiveActionResult SubmitGift(
        SimulationEngine engine,
        string viewerId,
        string? rawNickname,
        LiveSide side,
        LiveGiftTier tier)
    {
        if (engine.IsCompleted)
            return new LiveActionResult(false, "run_completed", "本局已结算");

        // 严格遵守 L1/L2 付费红线：默认冷启动关闭 L1 有界环境事件，且在收官/部署敏感窗口锁定
        if (!EnableL1EnvironmentalEvents)
            return new LiveActionResult(false, "l1_disabled", "当前处于冷启动 L0 观赏期，付费环境事件已关闭");
        if (IsInL1SensitiveLockWindow(engine))
            return new LiveActionResult(false, "l1_locked_window", "收官/部署敏感窗口期间已锁定环境干预事件");

        string safeNick = SanitizeViewerNickname(rawNickname, viewerId);
        HasAnyLiveEvent = true;

        var rule = ResolveRule(side, tier);
        var key = (side, tier);
        int used = _giftUsedCount.TryGetValue(key, out int u) ? u : 0;

        // 红蓝冠名各自独立计算上限（互不挤占叠加）
        if (tier == LiveGiftTier.Title)
        {
            int sideSponsored = side == LiveSide.Blue ? _blueSponsoredCount : _redSponsoredCount;
            if (sideSponsored >= Rules.MaxSponsoredTitlesPerRun)
                return new LiveActionResult(false, "title_cap", $"{(side == LiveSide.Blue ? "蓝方" : "红方")}冠名已达上限({Rules.MaxSponsoredTitlesPerRun})");
        }
        if (used >= rule.MaxPerRun)
            return new LiveActionResult(false, "run_cap", "该档礼物已达本局上限");

        // 对冲窗口期间允许蓝方护盾/红方迷雾无视普通 CD 即时拦截！
        bool isInterceptingThunder = _activeClash == LiveClashKind.RedThunderstormLock && side == LiveSide.Blue && tier is LiveGiftTier.Medium or LiveGiftTier.High;
        bool isInterceptingSkyEye = _activeClash == LiveClashKind.BlueSkyEyeSearch && side == LiveSide.Red && tier is LiveGiftTier.Medium or LiveGiftTier.High;

        if (!isInterceptingThunder && !isInterceptingSkyEye && _lastGiftAtSec.TryGetValue(key, out double lastSec))
        {
            double remainCd = rule.CooldownSec - (_clockSec - lastSec);
            if (remainCd > 0.05)
                return new LiveActionResult(false, "cooldown", $"冷却中 ({MathF.Ceiling((float)remainCd):0}s)");
        }

        _lastGiftAtSec[key] = _clockSec;
        _giftUsedCount[key] = used + 1;

        // 1) 即时拦截：蓝方护盾拦截红方 12s 雷暴（或怪兽局「高频干扰弹」拦截「生物信息素狂化」）
        if (isInterceptingThunder)
        {
            _activeClash = LiveClashKind.None;
            _activeClashBanner = string.Empty;
            var kmInt = engine.ActiveKaijuModule;
            if (kmInt != null && kmInt.IsActive)
            {
                kmInt.ApplyJammerSuppression(12.0f);
                return new LiveActionResult(
                    true, "intercept_kaiju_jammer",
                    $"📡 {safeNick} 发射高频干扰弹，成功拦截信息素狂化并压制巨兽 12s！",
                    -1, LiveSide.Blue, tier, TriggerP0ZeroCost: false, CutCameraCloseup: true);
            }
            engine.Helipad.FuelPercent = Math.Clamp(engine.Helipad.FuelPercent + 5f, 0f, 100f);
            var hero = PickMostCriticalCitizen(engine);
            if (hero != null)
                hero.PushMemory(engine.ElapsedSimHours, $"[守护神迹] 天穹蓝盾拦截了红方雷暴，保住了城郊停机坪！", 0.90f);
            return new LiveActionResult(
                true, "intercept_thunder",
                $"🛡️ {safeNick} 撑开蓝方护盾，成功拦截红方雷暴！（机坪+5%油）",
                hero?.Id ?? -1, LiveSide.Blue, tier, TriggerP0ZeroCost: hero != null, CutCameraCloseup: true);
        }

        // 2) 即时拦截：红方暗流迷雾掐断蓝方 10s 天眼
        if (isInterceptingSkyEye)
        {
            _activeClash = LiveClashKind.None;
            _activeClashBanner = string.Empty;
            _skyEyeEndsAtSec = 0;
            return new LiveActionResult(
                true, "intercept_skyeye",
                $"🌫️ {safeNick} 释放暗流迷雾，强行掐断蓝方天眼搜查！",
                -1, LiveSide.Red, tier, CutCameraCloseup: false);
        }

        return (side, tier) switch
        {
            (LiveSide.Blue, LiveGiftTier.Small) => ApplySmallBlue(engine, safeNick, rule),
            (LiveSide.Red, LiveGiftTier.Small) => ApplySmallRed(engine, safeNick, rule),
            (LiveSide.Blue, LiveGiftTier.Medium) => ApplyMediumBlue(engine, safeNick),
            (LiveSide.Red, LiveGiftTier.Medium) => ApplyMediumRed(engine, safeNick),
            (LiveSide.Blue, LiveGiftTier.High) => ApplyHighBlueSkyEye(engine, safeNick),
            (LiveSide.Red, LiveGiftTier.High) => ApplyHighRedThunderstorm(engine, safeNick),
            (_, LiveGiftTier.Title) => ApplySponsorTitle(engine, safeNick, side),
            _ => new LiveActionResult(false, "invalid_gift", "未知礼物档位")
        };
    }

    private LiveActionResult ApplySmallBlue(SimulationEngine engine, string safeNick, LiveGiftRuleEntry rule)
    {
        var target = PickMostCriticalCitizen(engine);
        if (target != null)
        {
            target.SuppliesDays = MathF.Min(7.0f, target.SuppliesDays + rule.FoodBoostDays);
            target.Health = MathF.Min(1.0f, target.Health + 0.14f);
            target.Panic = MathF.Max(0f, target.Panic - 0.18f);
            target.PushMemory(engine.ElapsedSimHours, $"[空中应急补给] 关键时刻收到 {rule.FoodBoostDays:F1} 天口粮与急救包！", 0.90f);
            return new LiveActionResult(
                true, "blue_small_aid",
                $"🎁 {safeNick} 精准空投：{target.Occupation}{target.Name} 口粮+{rule.FoodBoostDays:F1}天",
                target.Id, LiveSide.Blue, LiveGiftTier.Small, TriggerP0ZeroCost: true, CutCameraCloseup: true);
        }

        engine.Helipad.FuelPercent = Math.Clamp(engine.Helipad.FuelPercent + rule.FuelDeltaPct, 0f, 100f);
        return new LiveActionResult(
            true, "blue_small_fuel",
            $"⛽ {safeNick} 支援停机坪燃油 +{rule.FuelDeltaPct:F0}%（当前 {engine.Helipad.FuelPercent:F0}%）",
            -1, LiveSide.Blue, LiveGiftTier.Small, CutCameraCloseup: true);
    }

    private LiveActionResult ApplySmallRed(SimulationEngine engine, string safeNick, LiveGiftRuleEntry rule)
    {
        engine.Helipad.FuelPercent = Math.Clamp(engine.Helipad.FuelPercent + rule.FuelDeltaPct, 0f, 100f);
        float oldX = engine.Grid.WindDirX;
        float oldZ = engine.Grid.WindDirZ;
        engine.Grid.SetWind(-oldZ, oldX, engine.Grid.WindSpeedMps);
        return new LiveActionResult(
            true, "red_small_sab",
            $"💨 {safeNick} 煽风渗油：风向突变，停机坪燃油 {rule.FuelDeltaPct:F0}%（余 {engine.Helipad.FuelPercent:F0}%）",
            -1, LiveSide.Red, LiveGiftTier.Small, CutCameraCloseup: false);
    }

    private LiveActionResult ApplyMediumBlue(SimulationEngine engine, string safeNick)
    {
        if (engine.CrisisPlan != null)
        {
            var hiddenClue = engine.CrisisPlan.InitialClues.FirstOrDefault(c => !c.IsNoise && !engine.CrisisPlan.DiscoveredClues.Contains(c.ClueText));
            if (hiddenClue != null)
            {
                engine.CrisisPlan.TryAddPublicClue(hiddenClue.ClueText);
                var specialist = PickBestSpecialist(engine) ?? PickMostCriticalCitizen(engine);
                if (specialist != null)
                {
                    if (!specialist.KnownClues.Contains(hiddenClue.ClueText))
                        specialist.KnownClues.Add(hiddenClue.ClueText);
                    specialist.PushMemory(engine.ElapsedSimHours, $"[情报支援] 截获了一条关键灾前真线索：{hiddenClue.ClueText}", 0.92f);
                }
                return new LiveActionResult(
                    true, "blue_med_clue",
                    $"🔎 {safeNick} 破译情报：公开 1 条关键真线索！",
                    specialist?.Id ?? -1, LiveSide.Blue, LiveGiftTier.Medium, TriggerP0ZeroCost: specialist != null, CutCameraCloseup: true);
            }
        }

        var toolOwner = engine.Agents.FirstOrDefault(a => a.IsAlive && !a.HasEscapedRegion && a.EquippedTool != null && a.EquippedTool.Durability < 0.95f)
                        ?? PickBestSpecialist(engine);
        if (toolOwner?.EquippedTool != null)
        {
            toolOwner.EquippedTool.Durability = 1.0f;
            toolOwner.PushMemory(engine.ElapsedSimHours, $"[装备支援] 手中【{toolOwner.EquippedTool.Name}】获得紧急检修，耐久已恢复满格！", 0.90f);
            return new LiveActionResult(
                true, "blue_med_repair",
                $"🛠️ {safeNick} 维修支援：{toolOwner.Name}【{toolOwner.EquippedTool.Name}】耐久已满！",
                toolOwner.Id, LiveSide.Blue, LiveGiftTier.Medium, TriggerP0ZeroCost: true, CutCameraCloseup: true);
        }

        engine.Helipad.FuelPercent = Math.Clamp(engine.Helipad.FuelPercent + 16f, 0f, 100f);
        return new LiveActionResult(
            true, "blue_med_fuel",
            $"⛽ {safeNick} 紧急调拨航油，停机坪燃油 +16%！",
            -1, LiveSide.Blue, LiveGiftTier.Medium, CutCameraCloseup: true);
    }

    private LiveActionResult ApplyMediumRed(SimulationEngine engine, string safeNick)
    {
        var sab = engine.Agents
            .Where(a => a.IsAlive && !a.HasEscapedRegion && a.IsSaboteur && !a.IsExposedOrExpelled)
            .OrderBy(a => CountNearbyWitnesses(engine, a.X, a.Z, 22f))
            .FirstOrDefault();

        if (sab != null)
        {
            sab.LastSabotageSimHour = -99f; // 立即清零 2.0h 破坏冷却
            sab.PushMemory(engine.ElapsedSimHours, "[暗流涌动] 周围视线暂时稀疏，你感觉动手的时机已成熟（请保持伪装发言）。", 0.85f);
            return new LiveActionResult(
                true, "red_med_urge",
                $"👁️ {safeNick} 催动暗流：某位潜伏者已重置破坏冷却！",
                sab.Id, LiveSide.Red, LiveGiftTier.Medium, TriggerP0ZeroCost: true, CutCameraCloseup: false);
        }

        engine.Helipad.FuelPercent = Math.Clamp(engine.Helipad.FuelPercent - 12f, 0f, 100f);
        return new LiveActionResult(
            true, "red_med_fuel",
            $"⚠️ {safeNick} 暗流渗漏：停机坪燃油骤降 -12%！",
            -1, LiveSide.Red, LiveGiftTier.Medium, CutCameraCloseup: true);
    }

    private LiveActionResult ApplyHighBlueSkyEye(SimulationEngine engine, string safeNick)
    {
        // 怪兽已登场时，蓝方高额自然映射为「高频干扰弹」（打断蓄力并压制移速 12s）
        var km = engine.ActiveKaijuModule;
        if (km != null && km.IsActive)
        {
            float suppressDur = Math.Max(6f, Rules.ThunderstormClashDurationSec);
            km.ApplyJammerSuppression(suppressDur);
            return new LiveActionResult(
                true, "kaiju_jammer",
                $"📡 {safeNick} 发射高频干扰弹！打断巨兽蓄力并压制移速 {suppressDur:F0}s！",
                -1, LiveSide.Blue, LiveGiftTier.High, CutCameraCloseup: true);
        }

        float dur = Math.Max(5f, Rules.SkyEyeDurationSec);
        _skyEyeEndsAtSec = _clockSec + dur;
        _activeClash = LiveClashKind.BlueSkyEyeSearch;
        _clashEndsAtSec = _skyEyeEndsAtSec;
        _clashActorNick = safeNick;
        _activeClashBanner = $"👁️ 天眼搜查生效（{dur:F0}s）！红方可刷迷雾强行掐断";

        var sab = engine.Agents.FirstOrDefault(a => a.IsAlive && !a.HasEscapedRegion && a.IsSaboteur && !a.IsExposedOrExpelled);
        if (sab != null)
        {
            var witness = engine.Agents.FirstOrDefault(a => a.IsAlive && a.Id != sab.Id && !a.IsSaboteur);
            witness?.PushMemory(engine.ElapsedSimHours, $"[天眼提示] 高空热成像发现 {sab.Name} 近期行动轨迹异常，建议重点查证。", 0.88f);
        }

        return new LiveActionResult(
            true, "blue_high_skyeye",
            $"👁️ {safeNick} 开启全城 {dur:F0}s 天眼搜查！（红方可刷迷雾反制）",
            sab?.Id ?? -1, LiveSide.Blue, LiveGiftTier.High, TriggerP0ZeroCost: false, CutCameraCloseup: true, RevealedSkyEye: true);
    }

    private LiveActionResult ApplyHighRedThunderstorm(SimulationEngine engine, string safeNick)
    {
        float dur = Math.Max(6f, Rules.ThunderstormClashDurationSec);
        _activeClash = LiveClashKind.RedThunderstormLock;
        _clashEndsAtSec = _clockSec + dur;
        _clashActorNick = safeNick;

        // 怪兽已登场时，红方高额 12s 对冲自然映射为「生物信息素狂化」
        var km = engine.ActiveKaijuModule;
        if (km != null && km.IsActive)
        {
            _activeClashBanner = $"🧪 生物信息素狂化倒计时（{dur:F0}s）！蓝方刷高频干扰弹可拦截";
            return new LiveActionResult(
                true, "kaiju_pheromone_frenzy_lock",
                $"🧪 {safeNick} 投掷生物信息素诱导狂化！蓝方有 {dur:F0}s 发射干扰弹拦截！",
                -1, LiveSide.Red, LiveGiftTier.High, CutCameraCloseup: true);
        }

        _activeClashBanner = $"⚡ 红方雷暴锁定停机坪（{dur:F0}s）！蓝方刷中/高额护盾可拦截";

        return new LiveActionResult(
            true, "red_high_thunderstorm",
            $"⚡ {safeNick} 召唤黑天鹅雷暴锁定停机坪！蓝方有 {dur:F0}s 拦截机会！",
            -1, LiveSide.Red, LiveGiftTier.High, CutCameraCloseup: true);
    }

    private LiveActionResult ApplySponsorTitle(SimulationEngine engine, string safeNick, LiveSide side)
    {
        NPCAgent? target = side == LiveSide.Blue
            ? engine.Agents.Where(a => a.IsAlive && !a.HasEscapedRegion && string.IsNullOrEmpty(a.SponsorTitle) && !a.IsSaboteur)
                .OrderByDescending(a => (a.IsKol ? 20 : 0) + a.SurvivedGenerations * 10 + a.KnownClues.Count)
                .FirstOrDefault()
            : engine.Agents.FirstOrDefault(a => a.IsAlive && !a.HasEscapedRegion && string.IsNullOrEmpty(a.SponsorTitle) && a.IsSaboteur);

        target ??= engine.Agents.FirstOrDefault(a => a.IsAlive && !a.HasEscapedRegion && string.IsNullOrEmpty(a.SponsorTitle));
        if (target == null)
            return new LiveActionResult(false, "no_title_target", "暂无可冠名市民");

        target.SponsorTitle = side == LiveSide.Blue ? "守护英雄" : "暗流首领";
        target.SponsorNickname = safeNick;
        if (side == LiveSide.Blue) _blueSponsoredCount++;
        else _redSponsoredCount++;
        target.PushMemory(engine.ElapsedSimHours, $"[荣耀冠名] 全城见证你被 {safeNick} 冠名为【{target.SponsorTitle}】！", 0.94f);

        return new LiveActionResult(
            true, side == LiveSide.Blue ? "title_blue" : "title_red",
            $"👑 {safeNick} 冠名 {target.Occupation}{target.Name} 为【{target.SponsorTitle}】！",
            target.Id, side, LiveGiftTier.Title, TriggerP0ZeroCost: true, CutCameraCloseup: true);
    }

    /// <summary>
    /// 每帧推进 60s 拔河结算、12s 对冲雷暴落雷结算与锁票状态检测
    /// </summary>
    public List<LiveActionResult> Tick(SimulationEngine engine, float dtSec)
    {
        _clockSec += Math.Max(0f, dtSec);
        var events = new List<LiveActionResult>(2);

        CheckAndApplyMysteryLock(engine);
        CheckAndApplyDestinyLock(engine);

        // 1. 结算 12s 对冲窗口到期
        if (_activeClash != LiveClashKind.None && _clockSec >= _clashEndsAtSec)
        {
            var finished = _activeClash;
            string actor = _clashActorNick;
            _activeClash = LiveClashKind.None;
            _activeClashBanner = string.Empty;

            if (finished == LiveClashKind.RedThunderstormLock)
            {
                var kmHit = engine.ActiveKaijuModule;
                if (kmHit != null && kmHit.IsActive)
                {
                    kmHit.TriggerPheromoneFrenzy();
                    events.Add(new LiveActionResult(
                        true, "kaiju_frenzy_hit",
                        $"🧪 无人拦截！{actor} 的生物信息素生效，巨兽技能冷却清零发起强袭！",
                        -1, LiveSide.Red, LiveGiftTier.High, CutCameraCloseup: true));
                }
                else
                {
                    engine.Helipad.FuelPercent = Math.Clamp(engine.Helipad.FuelPercent - 18f, 0f, 100f);
                    if (engine.Helipad.IsInspected)
                        engine.Helipad.IsInspected = false;
                    events.Add(new LiveActionResult(
                        true, "thunder_hit",
                        $"⚡ 无人拦截！{actor} 的雷暴击中停机坪（燃油-18%，需重新检修）",
                        -1, LiveSide.Red, LiveGiftTier.High, CutCameraCloseup: true));
                }
            }
            else if (finished == LiveClashKind.BlueSkyEyeSearch)
            {
                _skyEyeEndsAtSec = 0;
                events.Add(new LiveActionResult(
                    true, "skyeye_end",
                    "👁️ 天眼搜查 10s 窗口已结束，暗红追踪环已收回",
                    -1, LiveSide.Blue, LiveGiftTier.High));
            }
        }

        // 2. 结算 60s 红蓝民意拔河
        if ((_clockSec - _tugWindowStartSec) >= Rules.TugWindowSec)
        {
            int b = _tugBlueVotes;
            int r = _tugRedVotes;
            _tugBlueVotes = 0;
            _tugRedVotes = 0;
            _tugWindowStartSec = _clockSec;

            if (b > r)
            {
                var calmTarget = engine.Agents
                    .Where(a => a.IsAlive && !a.HasEscapedRegion)
                    .OrderByDescending(a => a.Panic)
                    .FirstOrDefault();
                if (calmTarget != null)
                {
                    calmTarget.Panic = MathF.Max(0f, calmTarget.Panic - 0.15f);
                    calmTarget.PushMemory(engine.ElapsedSimHours, "[民意鼓舞] 感受到大家的鼓励，心情略微安定下来。", 0.72f);
                }
                events.Add(new LiveActionResult(
                    true, "tug_blue_win",
                    $"🛡️ 蓝方赢得本轮拔河（{b}:{r}），危急市民恐慌-15%！",
                    calmTarget?.Id ?? -1, LiveSide.Blue));
            }
            else if (r > b)
            {
                engine.Grid.SetWind(engine.Grid.WindDirX, engine.Grid.WindDirZ, MathF.Min(18f, engine.Grid.WindSpeedMps + 2.5f));
                events.Add(new LiveActionResult(
                    true, "tug_red_win",
                    $"🔥 红方赢得本轮拔河（{r}:{b}），全城阵风短暂加剧！",
                    -1, LiveSide.Red));
            }
        }

        return events;
    }

    public LivePkHudSnapshot BuildHudSnapshot()
    {
        int totalTug = _tugBlueVotes + _tugRedVotes;
        float blueRatio = totalTug > 0 ? _tugBlueVotes / (float)totalTug : 0.5f;
        float tugRemain = MathF.Max(0f, Rules.TugWindowSec - (float)(_clockSec - _tugWindowStartSec));
        float clashRemain = _activeClash != LiveClashKind.None ? MathF.Max(0f, (float)(_clashEndsAtSec - _clockSec)) : 0f;
        float skyRemain = IsSkyEyeActive ? MathF.Max(0f, (float)(_skyEyeEndsAtSec - _clockSec)) : 0f;

        int aliveVotes = _destinyVotes.Values.Count(v => v);
        int relayVotes = _destinyVotes.Values.Count(v => !v);

        return new LivePkHudSnapshot(
            IsLiveActive: HasAnyLiveEvent,
            TugBlueRatio: blueRatio,
            TugBlueVotes: _tugBlueVotes,
            TugRedVotes: _tugRedVotes,
            TugRemainSec: tugRemain,
            MysteryLocked: _mysteryLocked,
            MysteryLockReason: _mysteryLockReason,
            MysterySlotVotes: (int[])_mysterySlotCounts.Clone(),
            ActiveClash: _activeClash,
            ActiveClashRemainSec: clashRemain,
            ActiveClashBanner: _activeClashBanner,
            SkyEyeActive: IsSkyEyeActive,
            SkyEyeRemainSec: skyRemain,
            SponsoredCount: _blueSponsoredCount + _redSponsoredCount,
            ConversionsUsed: _conversionsUsed,
            BlueSponsoredCount: _blueSponsoredCount,
            RedSponsoredCount: _redSponsoredCount,
            DestinyGuessActive: _destinyActive,
            DestinyLocked: _destinyLocked,
            DestinyLockReason: _destinyLockReason,
            DestinyAliveVotes: aliveVotes,
            DestinyRelayVotes: relayVotes,
            DestinyWinnerLabel: _destinyWinnerLabel);
    }

    /// <summary>
    /// 终局结算「🏆 本局慧眼神探榜 Top 5」（最早锁定投中真凶的前 5 位安全脱敏观众）
    /// </summary>
    public List<DetectiveRankEntry> BuildTopDetectives(SimulationEngine engine, IReadOnlyList<BroadcastSuspectSlot> suspectSlots)
    {
        var result = new List<DetectiveRankEntry>(5);
        if (engine.Config.SaboteurMode == SaboteurMode.Off || suspectSlots.Count == 0)
            return result;

        var sabIds = engine.Agents.Where(a => a.IsSaboteur).Select(a => a.Id).ToHashSet();
        var slotMap = suspectSlots.ToDictionary(s => s.SlotNumber);

        var winners = _mysteryVotes.Values
            .Where(b => slotMap.TryGetValue(b.SlotNumber, out var slot) && sabIds.Contains(slot.NpcId))
            .OrderBy(b => b.SubmittedAtSec)
            .Take(5);

        foreach (var w in winners)
        {
            var slot = slotMap[w.SlotNumber];
            result.Add(new DetectiveRankEntry(w.MaskedNick, w.SlotNumber, slot.DisplayName, w.SubmittedAtSec));
        }
        return result;
    }

    private LiveGiftRuleEntry ResolveRule(LiveSide side, LiveGiftTier tier) => (side, tier) switch
    {
        (LiveSide.Blue, LiveGiftTier.Small) => Rules.SmallBlue,
        (LiveSide.Red, LiveGiftTier.Small) => Rules.SmallRed,
        (LiveSide.Blue, LiveGiftTier.Medium) => Rules.MediumBlue,
        (LiveSide.Red, LiveGiftTier.Medium) => Rules.MediumRed,
        (LiveSide.Blue, LiveGiftTier.High) => Rules.HighBlue,
        (LiveSide.Red, LiveGiftTier.High) => Rules.HighRed,
        _ => Rules.TitleGrant
    };

    private static NPCAgent? PickMostCriticalCitizen(SimulationEngine engine) =>
        engine.Agents
            .Where(a => a.IsAlive && !a.HasEscapedRegion && !a.IsSaboteur)
            .OrderByDescending(a =>
                (a.IsBleeding ? 100 : 0)
                + (a.SuppliesDays < 0.5f ? 80 : 0)
                + (!string.IsNullOrEmpty(a.SponsorTitle) ? 55 : 0)
                + (a.IsKol ? 20 : 0)
                + (1f - a.Health) * 40f)
            .FirstOrDefault();

    private static NPCAgent? PickBestSpecialist(SimulationEngine engine) =>
        engine.Agents
            .Where(a => a.IsAlive && !a.HasEscapedRegion && !a.IsSaboteur)
            .OrderByDescending(a => (a.EquippedTool != null ? 15 : 0) + a.KnownClues.Count * 5 + (a.IsKol ? 10 : 0))
            .FirstOrDefault();

    private static int CountNearbyWitnesses(SimulationEngine engine, float x, float z, float radius)
    {
        float r2 = radius * radius;
        int c = 0;
        for (int i = 0; i < engine.Agents.Count; i++)
        {
            var a = engine.Agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.IsSaboteur) continue;
            float dx = a.X - x;
            float dz = a.Z - z;
            if (dx * dx + dz * dz <= r2) c++;
        }
        return c;
    }
}
