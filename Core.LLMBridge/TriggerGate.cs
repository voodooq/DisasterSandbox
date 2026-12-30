namespace Core.LLMBridge;

/// <summary>
/// 大模型决策触发优先级（数值越小优先级越高）
/// </summary>
public enum TriggerPriority : byte
{
    P0_PlayerSelected = 0, // 玩家点击/聚焦的 NPC（最高优先级，立即响应不干等凑批）
    P1_KeyRole = 1,        // 社区领袖、医生、警员等可带动社会分化的关键角色
    P2_EventCitizen = 2    // 经历信念跃迁、弃车、近火或重大事件的普通市民
}

public sealed record TriggerRequest(
    int NpcId,
    TriggerPriority Priority,
    string Reason,
    double EnqueuedAtSec
);

public sealed class TriggerGateOptions
{
    public int MinBatchSize { get; init; } = 4;
    public int MaxBatchSize { get; init; } = 6;
    public double MaxBatchWaitSeconds { get; init; } = 1.2;
    public int MaxInFlightRequests { get; init; } = 2;
    public int MaxRequestsPerSecond { get; init; } = 2;
    /// <summary>
    /// 两次自动发车之间的最小时间间隔（秒）：0 = 不限速；接高速在线云端 API 时可设为 2.5~12 秒防止刷屏与过度消耗额度
    /// </summary>
    public double MinIntervalBetweenRequestsSeconds { get; init; } = 0.0;

    // 分级单人冷却时间（秒）：默认兼顾响应体感与云端 Token 省钱护栏
    public double CooldownP0Seconds { get; init; } = 6.0;
    public double CooldownP1Seconds { get; init; } = 32.0;
    public double CooldownP2Seconds { get; init; } = 50.0;
}

/// <summary>
/// P0 / P1 / P2 优先级触发门控队列：
/// - 支持同 NPC 自动去重与 P0 升权；
/// - 强制执行分级单人冷却、最大在途并发数与每秒最大请求数滑动窗口限流；
/// - 常规 P1/P2 凑齐 4~6 人批量发车压缩 Prompt 开销，遇到 P0 玩家聚焦时立即发车保交互体感。
/// </summary>
public sealed class TriggerGate
{
    private readonly TriggerGateOptions _options;
    private readonly object _sync = new();
    private readonly Dictionary<int, TriggerRequest> _pending = new();
    private readonly Dictionary<int, double> _cooldownUntil = new();
    private readonly Queue<double> _dispatchTimestamps = new();
    private double _minRequestIntervalSec;
    private double _lastDispatchTimeSec = -9999.0;

    public int InFlightCount { get; private set; }
    public int PendingCount { get { lock (_sync) return _pending.Count; } }
    public double MinRequestIntervalSeconds { get { lock (_sync) return _minRequestIntervalSec; } }

    public TriggerGate(TriggerGateOptions? options = null)
    {
        _options = options ?? new TriggerGateOptions();
        _minRequestIntervalSec = Math.Clamp(_options.MinIntervalBetweenRequestsSeconds, 0.0, 60.0);
    }

    /// <summary>
    /// 运行时动态调整两次自动 AI 思考之间的最小节拍间隔（秒），实时生效无需重开局
    /// </summary>
    public void SetMinRequestInterval(double seconds)
    {
        lock (_sync)
        {
            _minRequestIntervalSec = Math.Clamp(seconds, 0.0, 60.0);
        }
    }

    public bool Enqueue(
        int npcId,
        TriggerPriority priority,
        string reason,
        double nowSec,
        bool bypassCooldown = false)
    {
        lock (_sync)
        {
            // 若已在冷却期且非强制绕过，拦截重复触发（允许 P0 覆盖低优先级遗留长冷却：仅在超 2s 后可重新点选）
            if (!bypassCooldown && _cooldownUntil.TryGetValue(npcId, out double readyAt) && nowSec < readyAt)
            {
                if (priority != TriggerPriority.P0_PlayerSelected)
                    return false;

                // 若距离 P0 冷却截止还剩大量时间（说明刚由 P1/P2 写入长冷却），允许 P0 提前唤醒
                double remaining = readyAt - nowSec;
                if (remaining <= _options.CooldownP0Seconds)
                    return false;
            }

            if (_pending.TryGetValue(npcId, out var existing))
            {
                // 同 NPC 已在排队：仅当新请求优先级更高时自动升权
                if (priority < existing.Priority)
                {
                    _pending[npcId] = new TriggerRequest(npcId, priority, reason, existing.EnqueuedAtSec);
                    return true;
                }
                return false;
            }

            _pending[npcId] = new TriggerRequest(npcId, priority, reason, nowSec);
            return true;
        }
    }

    /// <summary>
    /// 尝试按优先级与限流策略提取一批（最多 4~6 名）NPC 供异步 LLM 网关发送
    /// </summary>
    public bool TryDequeueBatch(double nowSec, List<TriggerRequest> outputBatch)
        => TryDequeueBatch(nowSec, outputBatch, fairScoreProvider: null);

    /// <summary>
    /// 支持动态公平性评分的出队接口：P0 玩家点击永远置顶，其余请求按 fairScoreProvider 降序竞争，
    /// 彻底避免静态 P1 优先级长期饿死 P2/低思考次数市民。
    /// </summary>
    public bool TryDequeueBatch(
        double nowSec,
        List<TriggerRequest> outputBatch,
        Func<TriggerRequest, double>? fairScoreProvider)
    {
        outputBatch.Clear();

        lock (_sync)
        {
            if (_pending.Count == 0) return false;
            if (InFlightCount >= _options.MaxInFlightRequests) return false;

            // 清理 1 秒滑动窗口之前的历史发车时间戳
            while (_dispatchTimestamps.Count > 0 && nowSec - _dispatchTimestamps.Peek() >= 1.0)
                _dispatchTimestamps.Dequeue();

            if (_dispatchTimestamps.Count >= _options.MaxRequestsPerSecond)
                return false;

            bool hasP0 = false;
            double oldestEnqueued = double.MaxValue;
            foreach (var req in _pending.Values)
            {
                if (req.Priority == TriggerPriority.P0_PlayerSelected) hasP0 = true;
                if (req.EnqueuedAtSec < oldestEnqueued) oldestEnqueued = req.EnqueuedAtSec;
            }

            // 在线高速 LLM 节拍限速：非玩家手动点选（P0）的自动轮询严格遵守最小发车间隔，防止气泡刷屏与烧 Token
            if (!hasP0 && _minRequestIntervalSec > 0.001 && (nowSec - _lastDispatchTimeSec) < _minRequestIntervalSec)
                return false;

            // 常规队列等待凑满 4~6 人以最大化批量效率；若包含 P0 玩家选中或等待超时则立即发车
            bool batchReady = hasP0
                || _pending.Count >= _options.MinBatchSize
                || (nowSec - oldestEnqueued) >= _options.MaxBatchWaitSeconds;

            if (!batchReady) return false;

            // 排序挑选最高优先级的最多 MaxBatchSize 条请求
            var sorted = new List<TriggerRequest>(_pending.Values);
            if (fairScoreProvider != null)
            {
                var scores = new Dictionary<int, double>(sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                    scores[sorted[i].NpcId] = fairScoreProvider(sorted[i]);

                sorted.Sort((a, b) =>
                {
                    bool aP0 = a.Priority == TriggerPriority.P0_PlayerSelected;
                    bool bP0 = b.Priority == TriggerPriority.P0_PlayerSelected;
                    if (aP0 != bP0) return aP0 ? -1 : 1;

                    int sCmp = scores[b.NpcId].CompareTo(scores[a.NpcId]);
                    if (sCmp != 0) return sCmp;
                    return a.EnqueuedAtSec.CompareTo(b.EnqueuedAtSec);
                });
            }
            else
            {
                sorted.Sort(static (a, b) =>
                {
                    int p = a.Priority.CompareTo(b.Priority);
                    return p != 0 ? p : a.EnqueuedAtSec.CompareTo(b.EnqueuedAtSec);
                });
            }

            int take = Math.Min(_options.MaxBatchSize, sorted.Count);
            for (int i = 0; i < take; i++)
            {
                var req = sorted[i];
                outputBatch.Add(req);
                _pending.Remove(req.NpcId);
                _cooldownUntil[req.NpcId] = nowSec + GetCooldownSeconds(req.Priority);
            }

            InFlightCount++;
            _lastDispatchTimeSec = nowSec;
            _dispatchTimestamps.Enqueue(nowSec);
            return true;
        }
    }

    public void NotifyRequestCompleted()
    {
        lock (_sync)
        {
            if (InFlightCount > 0) InFlightCount--;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _pending.Clear();
            _cooldownUntil.Clear();
            _dispatchTimestamps.Clear();
            _lastDispatchTimeSec = -9999.0;
            InFlightCount = 0;
        }
    }

    private double GetCooldownSeconds(TriggerPriority priority) => priority switch
    {
        TriggerPriority.P0_PlayerSelected => _options.CooldownP0Seconds,
        TriggerPriority.P1_KeyRole => _options.CooldownP1Seconds,
        _ => _options.CooldownP2Seconds
    };
}
