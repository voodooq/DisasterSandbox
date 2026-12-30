namespace Core.Simulation.Broadcast;

public sealed record SubtitleEntry(
    int SpeakerNpcId,
    string SpeakerLabel,
    string TextZh,
    string TextEn,
    bool IsHighlight,
    float HoldDurationSec);

/// <summary>
/// P2 电影大字幕队列：
/// - 停留时长 = max(3.2s, 0.18s * 字数)，保证手机横屏观众从容读完；
/// - 仅收录导播锁定焦点人物及高分事件当事人发言，杜绝 50 人同时开口刷屏。
/// </summary>
public sealed class SubtitleQueue
{
    public const float MinHoldSeconds = 3.2f;
    public const float SecondsPerChar = 0.18f;
    public const int MaxQueuedItems = 3;
    public const float DedupeWindowSec = 14.0f;

    private readonly Queue<SubtitleEntry> _queue = new(4);
    private readonly Dictionary<string, float> _recentNormalizedLines = new(16, StringComparer.Ordinal);
    private SubtitleEntry? _active;
    private float _activeElapsedSec;
    private float _clockSec;

    public SubtitleEntry? ActiveSubtitle => _active;
    public int QueuedCount => _queue.Count;

    public void Reset()
    {
        _queue.Clear();
        _recentNormalizedLines.Clear();
        _active = null;
        _activeElapsedSec = 0f;
        _clockSec = 0f;
    }

    public static float ComputeHoldDurationSeconds(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return MinHoldSeconds;
        return MathF.Max(MinHoldSeconds, text.Trim().Length * SecondsPerChar);
    }

    public bool TryEnqueue(
        int speakerNpcId,
        string speakerLabel,
        string speechZh,
        bool isFocalOrHighPriority,
        string speechEn = "")
    {
        if (!isFocalOrHighPriority || string.IsNullOrWhiteSpace(speechZh)) return false;

        string cleanZh = speechZh.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (cleanZh.Length > 42) cleanZh = cleanZh[..41] + "…";

        // 14s 去重窗口：防止同一 NPC 反复复读或双端重复推送相同台词
        string normKey = $"{speakerNpcId}:{NormalizeSpeechKey(cleanZh)}";
        if (_recentNormalizedLines.TryGetValue(normKey, out float lastAt) && (_clockSec - lastAt) < DedupeWindowSec)
            return false;
        if (_active != null && _active.SpeakerNpcId == speakerNpcId && string.Equals(NormalizeSpeechKey(_active.TextZh), NormalizeSpeechKey(cleanZh), StringComparison.Ordinal))
            return false;
        _recentNormalizedLines[normKey] = _clockSec;
        if (_recentNormalizedLines.Count > 32)
        {
            var expired = _recentNormalizedLines.Where(kv => (_clockSec - kv.Value) >= DedupeWindowSec).Select(kv => kv.Key).ToList();
            for (int i = 0; i < expired.Count; i++) _recentNormalizedLines.Remove(expired[i]);
        }

        float hold = ComputeHoldDurationSeconds(cleanZh);
        var entry = new SubtitleEntry(speakerNpcId, speakerLabel, cleanZh, speechEn?.Trim() ?? string.Empty, true, hold);

        if (_active == null)
        {
            _active = entry;
            _activeElapsedSec = 0f;
            return true;
        }

        if (_queue.Count >= MaxQueuedItems)
            _queue.Dequeue();
        _queue.Enqueue(entry);
        return true;
    }

    public void Tick(float dtSec)
    {
        _clockSec += MathF.Max(0f, dtSec);
        if (_active == null)
        {
            PromoteNext();
            return;
        }

        _activeElapsedSec += dtSec;
        if (_activeElapsedSec >= _active.HoldDurationSec)
            PromoteNext();
    }

    public static string NormalizeSpeechKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        Span<char> buf = stackalloc char[Math.Min(text.Length, 48)];
        int n = 0;
        for (int i = 0; i < text.Length && n < buf.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c) || c is '，' or '。' or '！' or '？' or '、' or '!' or '?' or '.' or ',' or '…' or '“' or '”' or '「' or '」' or '"' or '\'')
                continue;
            buf[n++] = char.ToLowerInvariant(c);
        }
        return new string(buf[..n]);
    }

    private void PromoteNext()
    {
        if (_queue.Count > 0)
        {
            _active = _queue.Dequeue();
            _activeElapsedSec = 0f;
        }
        else
        {
            _active = null;
            _activeElapsedSec = 0f;
        }
    }
}
