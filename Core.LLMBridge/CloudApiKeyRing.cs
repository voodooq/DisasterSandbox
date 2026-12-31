using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Core.LLMBridge;

/// <summary>
/// 云端 API Key 槽位快照（严格脱敏：绝不保存或对外输出任何明文 Key 字符）
/// </summary>
public sealed record CloudKeySlotLease(
    int SlotIndex,
    string SlotLabel,
    string SecretKey,
    string Model,
    TimeSpan WaitBeforeSend);

/// <summary>
/// 云端多 API Key 轮询与多模型池自动容灾管理器（针对 NVIDIA NIM 40 RPM 限流与 24h 无人直播设计）：
/// 1. 支持 LLM_CLOUD_API_KEYS 逗号多 Key 均衡轮询（兼容单 Key）；
/// 2. 每 Key 独立 RPM 令牌桶（nvidia.com 默认 <= 32 RPM，间隔 >= 1.875s，杜绝突发 429）；
/// 3. 遇 429/503/超时立即冷却隔离当前 Key（优先读 Retry-After，默认 15s；401/403 隔离 10 分钟）；
/// 4. 主力模型连续故障达阈值时自动轮转至 LLM_CLOUD_MODELS 备选模型，5 分钟后自动探测切回主力；
/// 5. 对外状态与日志仅暴露槽位号（Key#1 / Key#2），严禁泄密任何 Key 字符。
/// </summary>
public sealed class CloudApiKeyRing
{
    public const int DefaultNvidiaMaxRpmPerKey = 32;
    public const int AuthFailureCooldownSeconds = 600;
    public const int DefaultTransientCooldownSeconds = 15;
    public const int DefaultModelFailoverThreshold = 3;
    public const int DefaultModelRecoverySeconds = 300;

    private sealed class KeySlotState
    {
        public int Index { get; init; }
        public string SlotLabel => $"Key#{Index + 1}";
        public string Secret { get; init; } = string.Empty;
        public DateTimeOffset CooldownUntilUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset NextAllowedRequestUtc { get; set; } = DateTimeOffset.MinValue;
        public int ConsecutiveFailures { get; set; }
    }

    private readonly object _sync = new();
    private readonly List<KeySlotState> _slots = new();
    private readonly List<string> _models = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _minKeyInterval;
    private readonly int _modelFailoverThreshold;

    private int _roundRobinCursor;
    private int _activeModelIndex;
    private int _consecutiveModelFailures;
    private DateTimeOffset _modelRecoveryCheckUtc = DateTimeOffset.MinValue;
    private string _lastTransitionLabel = string.Empty;

    public int KeyCount { get { lock (_sync) return _slots.Count; } }
    public int ModelCount { get { lock (_sync) return _models.Count; } }
    public int MaxRpmPerKey { get; }
    public bool HasAnyKey { get { lock (_sync) return _slots.Count > 0; } }

    public string ActiveModel
    {
        get
        {
            lock (_sync)
                return _models.Count > 0 ? _models[_activeModelIndex] : string.Empty;
        }
    }

    /// <summary>
    /// 轻量降级备选模型（当成本治理进入 L2 且模型池配置了 >=2 个模型时优先选用末位备选模型）
    /// </summary>
    public string LightweightModel
    {
        get
        {
            lock (_sync)
                return _models.Count > 1 ? _models[^1] : (_models.Count > 0 ? _models[0] : string.Empty);
        }
    }

    public CloudApiKeyRing(
        string baseUrl,
        IEnumerable<string> apiKeys,
        IEnumerable<string> models,
        int maxRpmPerKey = 0,
        int modelFailoverThreshold = DefaultModelFailoverThreshold,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _modelFailoverThreshold = Math.Max(1, modelFailoverThreshold);

        bool isNvidia = !string.IsNullOrWhiteSpace(baseUrl)
            && baseUrl.Contains("nvidia.com", StringComparison.OrdinalIgnoreCase);

        MaxRpmPerKey = maxRpmPerKey > 0
            ? Math.Clamp(maxRpmPerKey, 1, 120)
            : (isNvidia ? DefaultNvidiaMaxRpmPerKey : 0);

        _minKeyInterval = MaxRpmPerKey > 0
            ? TimeSpan.FromSeconds(60.0 / MaxRpmPerKey)
            : TimeSpan.Zero;

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        int idx = 0;
        if (apiKeys != null)
        {
            foreach (string raw in apiKeys)
            {
                string trimmed = (raw ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(trimmed) || !seenKeys.Add(trimmed)) continue;
                _slots.Add(new KeySlotState { Index = idx++, Secret = trimmed });
            }
        }

        var seenModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (models != null)
        {
            foreach (string raw in models)
            {
                string trimmed = (raw ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(trimmed) || !seenModels.Add(trimmed)) continue;
                _models.Add(trimmed);
            }
        }
        if (_models.Count == 0)
            _models.Add("default-model");
    }

    /// <summary>
    /// 从环境变量列表字符串解析多 Key（兼容逗号/分号/竖线/换行分隔，自动去重）
    /// </summary>
    public static List<string> ParseDelimitedValues(params string?[] sources)
    {
        var list = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? src in sources)
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            var parts = src.Split(new[] { ',', ';', '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string v = parts[i].Trim();
                if (!string.IsNullOrWhiteSpace(v) && seen.Add(v))
                    list.Add(v);
            }
        }
        return list;
    }

    /// <summary>
    /// 挑选下一个可用 Key 槽位（跳过当前已尝试与仍在冷却中的槽位；优先挑选令牌桶立即就绪的槽位）。
    /// </summary>
    public CloudKeySlotLease? AcquireNextSlot(ISet<int>? excludedSlotIndices = null, string? modelOverride = null)
    {
        lock (_sync)
        {
            if (_slots.Count == 0) return null;

            DateTimeOffset now = _utcNow();
            // 备选模型运行满恢复窗口后，尝试平滑切回主力模型 0
            if (_activeModelIndex > 0 && now >= _modelRecoveryCheckUtc)
            {
                _activeModelIndex = 0;
                _consecutiveModelFailures = 0;
            }

            KeySlotState? bestReady = null;
            KeySlotState? bestSoonest = null;
            DateTimeOffset bestReadyTime = DateTimeOffset.MaxValue;

            for (int offset = 0; offset < _slots.Count; offset++)
            {
                int idx = (_roundRobinCursor + offset) % _slots.Count;
                if (excludedSlotIndices != null && excludedSlotIndices.Contains(idx))
                    continue;

                var slot = _slots[idx];
                bool cooling = now < slot.CooldownUntilUtc;
                DateTimeOffset readyAt = slot.NextAllowedRequestUtc > slot.CooldownUntilUtc
                    ? slot.NextAllowedRequestUtc
                    : slot.CooldownUntilUtc;
                if (readyAt < now) readyAt = now;

                if (!cooling && slot.NextAllowedRequestUtc <= now)
                {
                    bestReady = slot;
                    break;
                }

                if (!cooling && (bestSoonest == null || readyAt < bestReadyTime))
                {
                    bestSoonest = slot;
                    bestReadyTime = readyAt;
                }
            }

            var chosen = bestReady ?? bestSoonest;
            if (chosen == null)
            {
                // 若全部未排除槽位都在冷却期，仅在未排除全部 Key 且处于首个尝试时选最早解冻者做兜底尝试
                if (excludedSlotIndices != null && excludedSlotIndices.Count > 0)
                    return null;

                DateTimeOffset soonest = DateTimeOffset.MaxValue;
                for (int offset = 0; offset < _slots.Count; offset++)
                {
                    int idx = (_roundRobinCursor + offset) % _slots.Count;
                    var slot = _slots[idx];
                    if (slot.CooldownUntilUtc < soonest)
                    {
                        soonest = slot.CooldownUntilUtc;
                        chosen = slot;
                    }
                }
                if (chosen == null) return null;
            }

            _roundRobinCursor = (chosen.Index + 1) % _slots.Count;

            DateTimeOffset sendAt = chosen.NextAllowedRequestUtc > chosen.CooldownUntilUtc
                ? chosen.NextAllowedRequestUtc
                : chosen.CooldownUntilUtc;
            TimeSpan wait = sendAt > now ? (sendAt - now) : TimeSpan.Zero;

            // 预占该 Key 的下一令牌桶发车时间，保证并发线程也不会在同一毫秒撞爆 40 RPM
            DateTimeOffset baseTime = wait > TimeSpan.Zero ? sendAt : now;
            if (_minKeyInterval > TimeSpan.Zero)
                chosen.NextAllowedRequestUtc = baseTime + _minKeyInterval;

            string leasedModel = !string.IsNullOrWhiteSpace(modelOverride)
                ? modelOverride.Trim()
                : _models[_activeModelIndex];
            return new CloudKeySlotLease(
                chosen.Index,
                chosen.SlotLabel,
                chosen.Secret,
                leasedModel,
                wait);
        }
    }

    public void ReportSuccess(int slotIndex, IReadOnlyList<string>? triedLabels = null)
    {
        lock (_sync)
        {
            if (slotIndex >= 0 && slotIndex < _slots.Count)
            {
                _slots[slotIndex].ConsecutiveFailures = 0;
                _slots[slotIndex].CooldownUntilUtc = DateTimeOffset.MinValue;
            }
            _consecutiveModelFailures = 0;
            if (triedLabels != null && triedLabels.Count > 0)
                _lastTransitionLabel = string.Join("→", triedLabels);
        }
    }

    /// <summary>
    /// 报告某槽位 HTTP / 超时故障：立即隔离冷却该 Key，并在连续故障达阈值时自动轮转至下一备选模型。
    /// </summary>
    public bool ReportFailure(
        int slotIndex,
        HttpStatusCode? statusCode,
        TimeSpan? retryAfterHeader,
        bool isTimeout,
        out bool modelRotated)
    {
        modelRotated = false;
        lock (_sync)
        {
            DateTimeOffset now = _utcNow();
            bool shouldCool = isTimeout
                || statusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.GatewayTimeout
                    or HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden
                    or HttpStatusCode.InternalServerError;

            if (slotIndex >= 0 && slotIndex < _slots.Count && shouldCool)
            {
                var slot = _slots[slotIndex];
                slot.ConsecutiveFailures++;

                TimeSpan cooldown = statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? TimeSpan.FromSeconds(AuthFailureCooldownSeconds)
                    : (retryAfterHeader.HasValue && retryAfterHeader.Value > TimeSpan.Zero
                        ? TimeSpan.FromSeconds(Math.Clamp(retryAfterHeader.Value.TotalSeconds, 1.0, 300.0))
                        : TimeSpan.FromSeconds(DefaultTransientCooldownSeconds));

                DateTimeOffset candidate = now + cooldown;
                if (candidate > slot.CooldownUntilUtc)
                    slot.CooldownUntilUtc = candidate;
            }

            // 模型级故障（排除单 Key 401/403 鉴权失效）累加后自动轮转至热备模型
            bool isModelLevelFailure = isTimeout
                || statusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.GatewayTimeout
                    or HttpStatusCode.InternalServerError;

            if (isModelLevelFailure && _models.Count > 1)
            {
                _consecutiveModelFailures++;
                if (_consecutiveModelFailures >= _modelFailoverThreshold)
                {
                    _activeModelIndex = (_activeModelIndex + 1) % _models.Count;
                    _consecutiveModelFailures = 0;
                    _modelRecoveryCheckUtc = now + TimeSpan.FromSeconds(DefaultModelRecoverySeconds);
                    modelRotated = true;
                }
            }

            return shouldCool;
        }
    }

    public bool TryRotateModel(out string newModel)
    {
        lock (_sync)
        {
            if (_models.Count <= 1)
            {
                newModel = _models.Count > 0 ? _models[0] : string.Empty;
                return false;
            }
            _activeModelIndex = (_activeModelIndex + 1) % _models.Count;
            _consecutiveModelFailures = 0;
            _modelRecoveryCheckUtc = _utcNow() + TimeSpan.FromSeconds(DefaultModelRecoverySeconds);
            newModel = _models[_activeModelIndex];
            return true;
        }
    }

    public bool IsSlotCooling(int slotIndex)
    {
        lock (_sync)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Count) return false;
            return _utcNow() < _slots[slotIndex].CooldownUntilUtc;
        }
    }

    public DateTimeOffset GetSlotCooldownUntil(int slotIndex)
    {
        lock (_sync)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Count) return DateTimeOffset.MinValue;
            return _slots[slotIndex].CooldownUntilUtc;
        }
    }

    public string GetSafeStatusSummary()
    {
        lock (_sync)
        {
            if (_slots.Count == 0) return "未配置Key";
            DateTimeOffset now = _utcNow();
            int healthy = 0;
            for (int i = 0; i < _slots.Count; i++)
                if (now >= _slots[i].CooldownUntilUtc) healthy++;

            string modelTag = _models.Count > 1 ? $" · 模{_activeModelIndex + 1}/{_models.Count}" : string.Empty;
            string transTag = !string.IsNullOrWhiteSpace(_lastTransitionLabel) ? $"[{_lastTransitionLabel}]" : string.Empty;
            string rpmTag = MaxRpmPerKey > 0 ? $" · ≤{MaxRpmPerKey}RPM/Key" : string.Empty;
            return $"Key池:{healthy}/{_slots.Count}{transTag}{modelTag}{rpmTag}";
        }
    }

    /// <summary>
    /// 从 HTTP 响应中安全解析 Retry-After 头（支持秒数与 HTTP-date）
    /// </summary>
    public static TimeSpan? ParseRetryAfter(HttpResponseHeaders? headers, DateTimeOffset nowUtc)
    {
        if (headers?.RetryAfter == null) return null;
        if (headers.RetryAfter.Delta.HasValue && headers.RetryAfter.Delta.Value > TimeSpan.Zero)
            return headers.RetryAfter.Delta.Value;
        if (headers.RetryAfter.Date.HasValue)
        {
            var diff = headers.RetryAfter.Date.Value - nowUtc;
            if (diff > TimeSpan.Zero) return diff;
        }
        return null;
    }

    /// <summary>
    /// 识别可能是默认开启思维链（thinking / reasoning）的混合推理模型名
    /// </summary>
    public static bool IsHybridThinkingModel(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return false;
        string m = modelName.Trim().ToLowerInvariant();
        return m.Contains("qwen3", StringComparison.Ordinal)
               || m.Contains("deepseek-r1", StringComparison.Ordinal)
               || m.Contains("nemotron", StringComparison.Ordinal)
               || m.Contains("thinking", StringComparison.Ordinal)
               || m.Contains("qwq", StringComparison.Ordinal);
    }

    private static readonly Regex ThinkBlockRegex = new(
        @"<think>.*?</think>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>
    /// 完整剥离非流式或拼接结果中的 &lt;think&gt;...&lt;/think&gt; 推理块（以及未闭合尾部 &lt;think&gt;）
    /// </summary>
    public static string StripThinkingBlocks(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string cleaned = ThinkBlockRegex.Replace(text, string.Empty);
        int unclosed = cleaned.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (unclosed >= 0)
            cleaned = cleaned[..unclosed];
        return cleaned.Trim();
    }

    /// <summary>
    /// 跨 SSE chunk 流式剥离 &lt;think&gt;...&lt;/think&gt; 状态的增量过滤器，保证半截标签与思考内容绝不污染 JSON 提取或气泡
    /// </summary>
    public sealed class StreamThinkingFilter
    {
        private const string OpenTag = "<think>";
        private const string CloseTag = "</think>";

        private readonly StringBuilder _buffer = new(64);
        private bool _insideThink;

        public string Push(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return string.Empty;
            _buffer.Append(delta);

            var output = new StringBuilder(delta.Length);
            while (_buffer.Length > 0)
            {
                string current = _buffer.ToString();
                if (_insideThink)
                {
                    int closeIdx = current.IndexOf(CloseTag, StringComparison.OrdinalIgnoreCase);
                    if (closeIdx >= 0)
                    {
                        _buffer.Remove(0, closeIdx + CloseTag.Length);
                        _insideThink = false;
                        continue;
                    }
                    // 保留最多 CloseTag.Length - 1 个末尾字符以防标签跨 chunk 拆分
                    int keep = Math.Min(_buffer.Length, CloseTag.Length - 1);
                    if (_buffer.Length > keep)
                        _buffer.Remove(0, _buffer.Length - keep);
                    break;
                }
                else
                {
                    int openIdx = current.IndexOf(OpenTag, StringComparison.OrdinalIgnoreCase);
                    if (openIdx >= 0)
                    {
                        if (openIdx > 0)
                            output.Append(current, 0, openIdx);
                        _buffer.Remove(0, openIdx + OpenTag.Length);
                        _insideThink = true;
                        continue;
                    }

                    // 检查末尾是否可能是未完整的 "<think>" 前缀
                    int partialLen = GetPartialTagPrefixLength(current, OpenTag);
                    int flushLen = current.Length - partialLen;
                    if (flushLen > 0)
                    {
                        output.Append(current, 0, flushLen);
                        _buffer.Remove(0, flushLen);
                    }
                    break;
                }
            }

            return output.ToString();
        }

        public string FlushRemaining()
        {
            if (_insideThink || _buffer.Length == 0)
            {
                _buffer.Clear();
                return string.Empty;
            }
            string rest = _buffer.ToString();
            _buffer.Clear();
            return rest;
        }

        private static int GetPartialTagPrefixLength(string text, string tag)
        {
            int maxCheck = Math.Min(text.Length, tag.Length - 1);
            for (int len = maxCheck; len >= 1; len--)
            {
                if (text.EndsWith(tag[..len], StringComparison.OrdinalIgnoreCase))
                    return len;
            }
            return 0;
        }
    }
}
