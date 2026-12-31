using System.Text.RegularExpressions;

namespace Core.Simulation.Live;

/// <summary>
/// 直播合规双闸门与一键停播控制器（Phase 1 核心合规护栏）：
/// 1. 全量输出敏感词拦截与安全替换（台词、独白、字幕、快讯、遗言均强制过滤，绝不漏出直播间）；
/// 2. broadcast_safe 安全灾种白名单校验（屏蔽核战/核弹/核爆/丧尸/全面战争/瘟疫等高敏灾种）；
/// 3. 远程告警事件队列与一键停播（Kill Switch）状态机，严守“合规负责”底线。
/// </summary>
public sealed class BroadcastContentGuard
{
    private readonly object _lock = new();
    private readonly List<string> _blockedTerms;
    private readonly Queue<BroadcastAlertEvent> _pendingAlerts = new();

    private static readonly string[] DefaultBlockedTerms =
    {
        // 极端暴力 / 血腥 / 自残导向词
        "自杀", "轻生", "跳楼", "割腕", "屠杀", "灭绝人性", "虐杀", "血洗", "碎尸", "爆头",
        // 涉黄涉赌涉政及平台违禁引流词
        "赌博", "下注", "押注", "竞猜", "外挂", "刷单", "微信加", "vx", "私信领",
        "色情", "约炮", "裸聊", "毒品", "冰毒", "海洛因", "枪支弹药", "制造炸药", "土制炸弹"
    };

    private static readonly string[] UnsafeBroadcastDisasterKeywords =
    {
        "核弹", "核爆", "核战", "核辐射", "原子弹",
        "丧尸", "尸潮", "僵尸",
        "全面战争", "轰炸", "空袭", "战争", "屠城",
        "瘟疫", "病毒", "传染", "生化",
        "氯气", "化工厂", "剧毒", "自杀"
    };

    public bool Enabled { get; set; } = true;
    public bool KillSwitchTriggered { get; private set; }
    public string KillSwitchReason { get; private set; } = string.Empty;
    public int BlockedOutputCount { get; private set; }

    public BroadcastContentGuard(IEnumerable<string>? extraBlockedTerms = null)
    {
        _blockedTerms = new List<string>(DefaultBlockedTerms);
        if (extraBlockedTerms != null)
        {
            foreach (string raw in extraBlockedTerms)
            {
                string trimmed = raw.Trim();
                if (!string.IsNullOrEmpty(trimmed) && !_blockedTerms.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    _blockedTerms.Add(trimmed);
            }
        }
    }

    /// <summary>
    /// 全量清洗即将上屏或送入 TTS 的文本；命中敏感词时执行脱敏替换并累加审计计数。
    /// </summary>
    public string SanitizeBroadcastText(string? raw, string fallback = "（该条表述已由合规网关屏蔽）")
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        if (!Enabled) return raw.Trim();

        string cleaned = raw.Trim();
        // 剥离异常控制字符与潜在连续 URL 引流
        cleaned = Regex.Replace(cleaned, @"https?://\S+", "[链接已屏蔽]", RegexOptions.IgnoreCase);

        bool hit = false;
        lock (_lock)
        {
            for (int i = 0; i < _blockedTerms.Count; i++)
            {
                string term = _blockedTerms[i];
                if (cleaned.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    cleaned = Regex.Replace(cleaned, Regex.Escape(term), "***", RegexOptions.IgnoreCase);
                    hit = true;
                }
            }

            if (hit)
                BlockedOutputCount++;
        }

        // 若替换后几乎无有效文字则使用安全兜底文案
        string stripped = cleaned.Replace("*", string.Empty).Trim();
        if (hit && stripped.Length < 2)
            return fallback;

        return cleaned;
    }

    /// <summary>
    /// 校验灾难标题是否允许在 broadcast_safe 直播安全包中出场
    /// </summary>
    public static bool IsBroadcastSafeDisasterTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        for (int i = 0; i < UnsafeBroadcastDisasterKeywords.Length; i++)
        {
            if (title.Contains(UnsafeBroadcastDisasterKeywords[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 触发一键停播与远程告警事件（幂等；由运维界面/网关或重大合规异常调用）
    /// </summary>
    public void TriggerKillSwitch(string reason, string severity = "critical")
    {
        lock (_lock)
        {
            if (!KillSwitchTriggered)
            {
                KillSwitchTriggered = true;
                KillSwitchReason = string.IsNullOrWhiteSpace(reason) ? "手动一键停播" : reason.Trim();
            }
            _pendingAlerts.Enqueue(new BroadcastAlertEvent(
                DateTimeOffset.Now,
                severity,
                "kill_switch",
                KillSwitchReason));
        }
    }

    /// <summary>
    /// 复位一键停播开关（仅运维人工确认恢复后调用）
    /// </summary>
    public void ResetKillSwitch()
    {
        lock (_lock)
        {
            KillSwitchTriggered = false;
            KillSwitchReason = string.Empty;
        }
    }

    public void RaiseAlert(string severity, string code, string message)
    {
        lock (_lock)
        {
            if (_pendingAlerts.Count >= 64) _pendingAlerts.Dequeue();
            _pendingAlerts.Enqueue(new BroadcastAlertEvent(DateTimeOffset.Now, severity, code, message));
        }
    }

    public List<BroadcastAlertEvent> DrainPendingAlerts()
    {
        lock (_lock)
        {
            var list = new List<BroadcastAlertEvent>(_pendingAlerts.Count);
            while (_pendingAlerts.Count > 0)
                list.Add(_pendingAlerts.Dequeue());
            return list;
        }
    }
}

public sealed record BroadcastAlertEvent(
    DateTimeOffset Timestamp,
    string Severity,
    string Code,
    string Message);
