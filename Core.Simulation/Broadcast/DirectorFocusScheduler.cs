namespace Core.Simulation.Broadcast;

/// <summary>
/// AutoDirector 2.0 四级镜头优先级。
/// </summary>
public enum DirectorFocusPriority : byte
{
    P0_Emergency = 0,   // 6s 灾变爆发、怪兽首现/逼近地标、破坏/指控对峙、最后一步化解、停机坪起飞
    P1_Highlight = 1,   // POV 濒危、倒地施救/遗言、停机坪抢修/加油、跨代遗物唤醒
    P2_Progression = 2, // 前往 8 座故事地标执行任务的活跃市民、高速撤离车辆
    P3_Ambient = 3      // POV 日常或人口最密集街区广角兜底巡游
}

public sealed record DirectorFocusRequest(
    DirectorFocusPriority Priority,
    string TargetKey,
    int TargetNpcId,
    float WorldX,
    float WorldZ,
    float HoldDurationSec,
    string ReasonLabel,
    bool IsPovProtagonist = false,
    DirectorShotKind ShotKind = DirectorShotKind.NpcCloseup,
    float ZoomMeters = 0f,
    float EndZoomMeters = 0f,
    float PitchRad = 0f,
    float EndPitchRad = 0f);

/// <summary>
/// 纯 C# 无引擎依赖的 AutoDirector 2.0 四级优先级镜头调度器：
/// - 锁镜时长：P0=7.0s / P1=5.5s / P2=4.5s；
/// - 最小停留保护窗 4.5s：保护窗内仅 P0 可打断 P2/P3，P0 之间不互相打断，低级或同级不打断；
/// - 同目标冷却 15.0s（POV 主角严格豁免冷却）；
/// - 25.0s 人工拖拽让权：接管期间仅更新待播队列，绝不抢镜。
/// </summary>
public sealed class DirectorFocusScheduler
{
    public const float P0HoldSec = 7.0f;
    public const float P1HoldSec = 5.5f;
    public const float P2HoldSec = 4.5f;
    public const float P3HoldSec = 6.0f;
    public const float MinHoldSec = 4.5f;
    public const float SameTargetCooldownSec = 15.0f;
    public const float ManualYieldDurationSec = 25.0f;
    public const int MaxQueueSize = 16;

    private readonly List<DirectorFocusRequest> _queue = new(MaxQueueSize);
    private readonly Dictionary<string, float> _targetLastFocusedSec = new(StringComparer.OrdinalIgnoreCase);

    private float _clockSec;
    private float _manualYieldUntilSec = -99f;
    private float _currentElapsedSec;
    private float _currentPlannedHoldSec;
    private DirectorFocusRequest? _current;

    public DirectorFocusRequest? Current => _current;
    public int PendingCount => _queue.Count;
    public bool IsYieldedToManual => _clockSec < _manualYieldUntilSec;
    public float ManualYieldRemainingSec => MathF.Max(0f, _manualYieldUntilSec - _clockSec);
    public float CurrentElapsedSec => _currentElapsedSec;
    public float CurrentPlannedHoldSec => _currentPlannedHoldSec;

    public static float DefaultHoldForPriority(DirectorFocusPriority priority) => priority switch
    {
        DirectorFocusPriority.P0_Emergency => P0HoldSec,
        DirectorFocusPriority.P1_Highlight => P1HoldSec,
        DirectorFocusPriority.P2_Progression => P2HoldSec,
        _ => P3HoldSec
    };

    public void Reset()
    {
        _queue.Clear();
        _targetLastFocusedSec.Clear();
        _clockSec = 0f;
        _manualYieldUntilSec = -99f;
        _currentElapsedSec = 0f;
        _currentPlannedHoldSec = 0f;
        _current = null;
    }

    public void NotifyManualPanStarted()
    {
        _manualYieldUntilSec = _clockSec + ManualYieldDurationSec;
    }

    public void ResumeImmediately()
    {
        _manualYieldUntilSec = -99f;
        if (_current != null)
            _currentElapsedSec = MathF.Max(_currentElapsedSec, _currentPlannedHoldSec);
    }

    /// <summary>
    /// 判断指定优先级的新请求当前是否允许立即抢占正在播放的镜头。
    /// </summary>
    public bool CanPreempt(DirectorFocusPriority incoming)
    {
        if (IsYieldedToManual) return false;
        if (_current == null) return true;

        var curPrio = _current.Priority;
        // 锁镜未到期时：P0 之间绝不互相打断；同级或更低优先级一律等待入队
        bool holdActive = _currentElapsedSec < _currentPlannedHoldSec;
        if (holdActive)
        {
            if (curPrio == DirectorFocusPriority.P0_Emergency && incoming == DirectorFocusPriority.P0_Emergency)
                return false;
            if (incoming >= curPrio) return false;
            // 最小停留保护窗内仅 P0 可打断 P2/P3
            if (_currentElapsedSec < MinHoldSec)
                return incoming == DirectorFocusPriority.P0_Emergency
                    && curPrio is DirectorFocusPriority.P2_Progression or DirectorFocusPriority.P3_Ambient;
            // 过最小停留窗后：P0 可打断 P1/P2/P3，P1 可打断 P2/P3
            return incoming < curPrio;
        }

        return true;
    }

    public bool IsTargetOnCooldown(DirectorFocusRequest req)
    {
        if (req.IsPovProtagonist || string.IsNullOrWhiteSpace(req.TargetKey))
            return false;
        return _targetLastFocusedSec.TryGetValue(req.TargetKey, out float lastSec)
            && (_clockSec - lastSec) < SameTargetCooldownSec;
    }

    /// <summary>
    /// 提交一条镜头焦点请求；若可立即抢占且不在冷却期则立刻切换，否则按优先级入队去重。
    /// </summary>
    public bool Submit(DirectorFocusRequest req, out bool switchedImmediately)
    {
        switchedImmediately = false;
        if (req == null) return false;

        if (IsTargetOnCooldown(req))
            return false;

        float holdSec = req.HoldDurationSec > 0.1f ? req.HoldDurationSec : DefaultHoldForPriority(req.Priority);
        var normalized = req with { HoldDurationSec = holdSec };

        if (CanPreempt(normalized.Priority))
        {
            Activate(normalized);
            switchedImmediately = true;
            return true;
        }

        EnqueueDedup(normalized);
        return true;
    }

    /// <summary>
    /// 推进调度时钟；人工接管期间绝不切镜，仅在保护窗结束或当前锁镜到期后弹出队列中最高优先可用请求。
    /// </summary>
    public bool Tick(float dtSec, out DirectorFocusRequest? selected)
    {
        selected = null;
        float dt = MathF.Max(0f, dtSec);
        bool wasYielded = IsYieldedToManual;
        _clockSec += dt;

        if (IsYieldedToManual)
            return false;

        if (wasYielded && _current != null)
            _currentElapsedSec = MathF.Max(_currentElapsedSec, _currentPlannedHoldSec);
        else
            _currentElapsedSec += dt;

        // 队列中若存在可在保护窗内打断当前镜头的 P0 请求，立即响应
        PruneCooldownItems();
        if (_queue.Count > 0)
        {
            var top = _queue[0];
            if (CanPreempt(top.Priority))
            {
                _queue.RemoveAt(0);
                Activate(top);
                selected = top;
                return true;
            }
        }

        return false;
    }

    private void Activate(DirectorFocusRequest req)
    {
        _current = req;
        _currentElapsedSec = 0f;
        _currentPlannedHoldSec = MathF.Max(0.5f, req.HoldDurationSec);
        if (!string.IsNullOrWhiteSpace(req.TargetKey))
            _targetLastFocusedSec[req.TargetKey] = _clockSec;
        // 清理队列中相同 TargetKey 的重复旧项
        if (!string.IsNullOrWhiteSpace(req.TargetKey))
            _queue.RemoveAll(q => string.Equals(q.TargetKey, req.TargetKey, StringComparison.OrdinalIgnoreCase));
    }

    private void EnqueueDedup(DirectorFocusRequest req)
    {
        if (!string.IsNullOrWhiteSpace(req.TargetKey))
        {
            for (int i = 0; i < _queue.Count; i++)
            {
                if (string.Equals(_queue[i].TargetKey, req.TargetKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (req.Priority <= _queue[i].Priority)
                        _queue[i] = req;
                    SortQueue();
                    return;
                }
            }
        }

        _queue.Add(req);
        SortQueue();
        while (_queue.Count > MaxQueueSize)
            _queue.RemoveAt(_queue.Count - 1);
    }

    private void PruneCooldownItems()
    {
        for (int i = _queue.Count - 1; i >= 0; i--)
        {
            if (IsTargetOnCooldown(_queue[i]))
                _queue.RemoveAt(i);
        }
    }

    private void SortQueue()
    {
        _queue.Sort((a, b) => a.Priority.CompareTo(b.Priority));
    }
}
