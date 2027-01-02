using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Core.Simulation.Crises;
using Core.Simulation.World;

namespace Core.Simulation.Analytics;

/// <summary>
/// 单次 LLM 主思考调用的遥测快照（随回调精准绑定到对应 NPC，避免并发下覆盖错位）
/// </summary>
public readonly record struct LlmCallTelemetry(
    int NpcId,
    string NpcName,
    double TtftSec,
    double GenSec,
    double TotalSec,
    bool TimedOut,
    bool MalformedJson,
    bool Succeeded,
    bool IsMock,
    bool HasCrisisAction = false,
    string? CrisisSkipReason = null,
    int InputTokens = 0,
    int OutputTokens = 0,
    int CachedTokens = 0,
    int RetryCount = 0);

/// <summary>
/// 轻量级自动测试日志落盘器：
/// - 跨局横向对比总表：runs_summary.csv（UTF-8 with BOM，Excel 双击直开不乱码，标准 RFC 4180 转义，锁文件自动降级 fallback）；
/// - 单局排障黑匣子：run_&lt;yyyyMMdd_HHmmss&gt;_&lt;sanitizedModel&gt;.jsonl（仅记录关键里程碑，严禁逐帧写坐标）；
/// - 所有 I/O 均包裹 try/catch 且微秒级完成，绝不抛异常中断仿真或终局结算。
/// </summary>
public sealed class RunTelemetryLogger
{
    public const string SummaryCsvFileName = "runs_summary.csv";

    public static readonly string[] SummaryCsvHeaders =
    {
        // 基础信息 (9)
        "RunId", "Timestamp", "ModelName", "ProviderMode", "Population",
        "Generation", "DisasterTitle", "ComplexityTier", "EndReason",
        // 推理与公平性 (11)
        "PreDisasterRealMinutes", "TotalRealMinutes", "TotalAiDecisions", "AvgDecisionsPerAgent",
        "UsedPreDisasterThoughtBudgetRatio", "AvgTtftSec", "AvgGenSec",
        "CrisisEvalCalls", "CrisisEvalSkipped", "CircuitBreakCount", "MalformedJsonCount",
        // 物理与博弈 (10)
        "CrisisStepsResolved", "CrisisTotalSteps", "HazardIntensityScale",
        "SupermarketInitDays", "SupermarketRemainingDays", "SupermarketEmptySimHour",
        "HelipadFinalFuelPct", "HelipadInspected", "HelipadState", "HelipadEvacuatedCount",
        // 终局产出 (4)
        "SurvivedCount", "SurvivalRatePct", "NewRelicsCount", "CatalogedRelicsTotal",
        // 第二期「暗流」隐藏破坏者统计 (6)
        "SaboteurMode", "SaboteurCount", "SabotageExecuted", "AccusationCount",
        "SaboteursExpelled", "InnocentsExpelled",
        // P3 直播互动隔离标识 (1)
        "LiveMode"
    };

    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonlOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _ioLock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Action<string> _warningSink;
    private readonly DateTimeOffset _createdAt;

    private string _modelName;
    private string _providerMode;
    private string _disasterTitle = string.Empty;
    private string _complexityTier = string.Empty;
    private double _runStartElapsedSec;
    private double? _preDisasterRealMinutes;
    private bool _runStartLogged;
    private bool _disasterBurstLogged;
    private bool _finalized;
    private float? _supermarketEmptySimHour;
    private float _lastSimHour;
    private float _lastCountdownHour;

    private int _totalAiDecisionsLogged;
    private double _ttftSumSec;
    private int _ttftCount;
    private double _genSumSec;
    private int _genCount;
    private int _circuitBreakCount;
    private int _malformedJsonCount;
    private int _nonEmptyCrisisActionCount;
    private readonly Dictionary<string, int> _crisisEvalSkipReasons = new(StringComparer.Ordinal);
    private int _saboteurTurnsLogged;
    private int _saboteurTurnsEmitted;
    private int _saboteurTurnsRejected;
    private long _inputTokensSum;
    private long _outputTokensSum;
    private long _cachedTokensSum;
    private int _retryCountSum;
    private readonly List<double> _latencySamplesSec = new(128);
    private readonly Dictionary<int, int> _npcDispatchCounts = new();
    private double _lastEventClockSec;
    private double _maxDeadAirSec;

    public string LogDirectory { get; }
    public string RunId { get; }
    public string SummaryCsvPath { get; }
    public string JsonlPath { get; }
    public string? LastFallbackCsvPath { get; private set; }
    public bool LiveMode { get; set; }
    public string PromptSha256 { get; set; } = string.Empty;
    public bool IsRunStarted { get { lock (_ioLock) return _runStartLogged; } }
    public bool IsFinalized { get { lock (_ioLock) return _finalized; } }
    public int TotalAiDecisionsLogged { get { lock (_ioLock) return _totalAiDecisionsLogged; } }

    public RunTelemetryLogger(
        string logDirectory,
        string modelName = "unknown",
        string providerMode = "Local",
        DateTimeOffset? timestampOverride = null,
        string? runIdOverride = null,
        Action<string>? warningSink = null)
    {
        LogDirectory = logDirectory;
        _createdAt = timestampOverride ?? DateTimeOffset.Now;
        _modelName = string.IsNullOrWhiteSpace(modelName) ? "unknown" : modelName.Trim();
        _providerMode = string.IsNullOrWhiteSpace(providerMode) ? "Local" : providerMode.Trim();
        _warningSink = warningSink ?? (msg => Console.WriteLine(msg));

        string shortSuffix = Guid.NewGuid().ToString("N")[..6];
        RunId = !string.IsNullOrWhiteSpace(runIdOverride)
            ? runIdOverride.Trim()
            : $"{_createdAt:yyyyMMdd_HHmmss}_{shortSuffix}";

        string sanitizedModel = SanitizeFileToken(_modelName);
        SummaryCsvPath = Path.Combine(LogDirectory, SummaryCsvFileName);

        string candidateJsonl = Path.Combine(LogDirectory, $"run_{_createdAt:yyyyMMdd_HHmmss}_{sanitizedModel}.jsonl");
        if (File.Exists(candidateJsonl))
            candidateJsonl = Path.Combine(LogDirectory, $"run_{_createdAt:yyyyMMdd_HHmmss}_{sanitizedModel}_{shortSuffix}.jsonl");
        JsonlPath = candidateJsonl;

        _runStartElapsedSec = 0.0;
        EnsureDirectorySafe();
    }

    /// <summary>
    /// 清洗模型名用于文件名，仅保留 ASCII 字母/数字/横杠/下划线/点并截断长度
    /// </summary>
    public static string SanitizeFileToken(string? raw, int maxLen = 32)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "unknown";
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        bool lastUnderscore = false;
        for (int i = 0; i < raw.Length && sb.Length < maxLen; i++)
        {
            char c = raw[i];
            bool ok = (c >= 'a' && c <= 'z')
                   || (c >= 'A' && c <= 'Z')
                   || (c >= '0' && c <= '9')
                   || c == '-' || c == '_' || c == '.';
            if (ok)
            {
                sb.Append(c);
                lastUnderscore = (c == '_');
            }
            else if (!lastUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }
        string cleaned = sb.ToString().Trim('_', '.');
        return cleaned.Length > 0 ? cleaned : "unknown";
    }

    /// <summary>
    /// 标准 RFC 4180 CSV 字段转义：含逗号、双引号或换行时包裹双引号并将内部双引号翻倍
    /// </summary>
    public static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        bool needsQuote = value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0;
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>
    /// 正式开局（通常在预热完成、灾种与危机烈度就绪后调用），锁定正式计时起点并写入 run_start 事件
    /// </summary>
    public void BeginRun(
        SimulationEngine engine,
        string? modelName = null,
        string? providerMode = null,
        string? disasterTitle = null)
    {
        lock (_ioLock)
        {
            if (_runStartLogged || _finalized) return;

            if (!string.IsNullOrWhiteSpace(modelName)) _modelName = modelName.Trim();
            if (!string.IsNullOrWhiteSpace(providerMode)) _providerMode = providerMode.Trim();
            _disasterTitle = !string.IsNullOrWhiteSpace(disasterTitle) ? disasterTitle.Trim() : engine.GetDisasterSummary();
            _complexityTier = ResolveComplexityTier(engine);
            _runStartElapsedSec = _clock.Elapsed.TotalSeconds;
            _runStartLogged = true;
            UpdateTimeAnchor(engine.ElapsedSimHours, engine.RemainingCountdownHours);

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(engine.ElapsedSimHours),
                ["countdownHour"] = Round2(engine.RemainingCountdownHours),
                ["event"] = "run_start",
                ["runId"] = RunId,
                ["seed"] = engine.Config.Seed,
                ["generation"] = engine.GenerationNumber,
                ["population"] = engine.Agents.Count,
                ["veteranCount"] = engine.StartingVeteranCount,
                ["model"] = _modelName,
                ["providerMode"] = _providerMode,
                ["disasterTitle"] = _disasterTitle,
                ["complexityTier"] = _complexityTier,
                ["intensityPreset"] = engine.Config.IntensityPreset.ToString(),
                ["promptSha256"] = PromptSha256,
                ["saboteurMode"] = engine.Config.SaboteurMode.ToString(),
                ["saboteurCount"] = engine.Agents.Count(a => a.IsSaboteur),
                ["povArchetype"] = Narrative.ProtagonistArchetypeSpec.ToEnvKey(engine.Config.PovArchetype),
                ["thoughtBudget"] = engine.PreDisasterThoughtBudget,
                ["supermarketInitDays"] = Round1(engine.SupermarketInitialStockDays)
            });
        }
    }

    /// <summary>
    /// 同步运行中途切换的模型/模式标签（例如用户在开局前调整下拉框）
    /// </summary>
    public void UpdateRuntimeModel(string? modelName, string? providerMode)
    {
        lock (_ioLock)
        {
            if (!string.IsNullOrWhiteSpace(modelName)) _modelName = modelName.Trim();
            if (!string.IsNullOrWhiteSpace(providerMode)) _providerMode = providerMode.Trim();
        }
    }

    public void LogLlmDone(
        float simHour,
        float countdownHour,
        LlmCallTelemetry call,
        float dtSimHours,
        float usedBudgetRatio)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);

            if (call.TimedOut) _circuitBreakCount++;
            if (call.MalformedJson) _malformedJsonCount++;
            if (call.HasCrisisAction) _nonEmptyCrisisActionCount++;
            if (!string.IsNullOrWhiteSpace(call.CrisisSkipReason))
            {
                _crisisEvalSkipReasons.TryGetValue(call.CrisisSkipReason, out int prevCnt);
                _crisisEvalSkipReasons[call.CrisisSkipReason] = prevCnt + 1;
            }
            if (call.InputTokens > 0) _inputTokensSum += call.InputTokens;
            if (call.OutputTokens > 0) _outputTokensSum += call.OutputTokens;
            if (call.CachedTokens > 0) _cachedTokensSum += call.CachedTokens;
            if (call.RetryCount > 0) _retryCountSum += call.RetryCount;
            if (call.TotalSec > 0.0 && _latencySamplesSec.Count < 4096) _latencySamplesSec.Add(call.TotalSec);
            if (call.NpcId >= 0)
            {
                _npcDispatchCounts.TryGetValue(call.NpcId, out int dCnt);
                _npcDispatchCounts[call.NpcId] = dCnt + 1;
            }
            double nowSec = _clock.Elapsed.TotalSeconds;
            if (_lastEventClockSec > 0.0)
            {
                double gap = Math.Max(0.0, nowSec - _lastEventClockSec);
                if (gap > _maxDeadAirSec) _maxDeadAirSec = gap;
            }
            _lastEventClockSec = nowSec;
            if (call.Succeeded || call.IsMock)
            {
                _totalAiDecisionsLogged++;
                if (!call.IsMock)
                {
                    if (call.TtftSec >= 0.0)
                    {
                        _ttftSumSec += call.TtftSec;
                        _ttftCount++;
                    }
                    if (call.GenSec >= 0.0)
                    {
                        _genSumSec += call.GenSec;
                        _genCount++;
                    }
                }
            }

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "llm_done",
                ["npcId"] = call.NpcId,
                ["npcName"] = call.NpcName,
                ["ttftSec"] = Round3(call.TtftSec),
                ["genSec"] = Round3(call.GenSec),
                ["totalSec"] = Round3(call.TotalSec),
                ["timedOut"] = call.TimedOut,
                ["malformedJson"] = call.MalformedJson,
                ["succeeded"] = call.Succeeded,
                ["isMock"] = call.IsMock,
                ["dtSimHours"] = Round3(dtSimHours),
                ["usedBudgetRatio"] = Round4(usedBudgetRatio),
                ["hasCrisisAction"] = call.HasCrisisAction,
                ["crisisSkipReason"] = call.CrisisSkipReason,
                ["inputTokens"] = call.InputTokens,
                ["outputTokens"] = call.OutputTokens,
                ["cachedTokens"] = call.CachedTokens,
                ["retryCount"] = call.RetryCount
            });
        }
    }

    public void LogCrisisEval(
        float simHour,
        float countdownHour,
        int actorId,
        string actorName,
        int targetStep,
        int progressBefore,
        int progressAfter,
        float dtCountdownHours,
        bool advanced,
        bool completed,
        bool startedDeployment,
        string feedback)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "crisis_eval",
                ["actorId"] = actorId,
                ["actorName"] = actorName,
                ["targetStep"] = targetStep,
                ["progressBefore"] = progressBefore,
                ["progressAfter"] = progressAfter,
                ["delta"] = progressAfter - progressBefore,
                ["dtCountdownHours"] = Round4(dtCountdownHours),
                ["advanced"] = advanced,
                ["completed"] = completed,
                ["startedDeployment"] = startedDeployment,
                ["feedback"] = feedback
            });
        }
    }

    public void LogSupermarket(
        float simHour,
        float countdownHour,
        int npcId,
        string npcName,
        float takenDays,
        float remainingDays,
        float initDays)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            float pct = initDays > 0.01f ? Math.Clamp(remainingDays * 100f / initDays, 0f, 100f) : 0f;

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "supermarket",
                ["npcId"] = npcId,
                ["npcName"] = npcName,
                ["takenDays"] = Round2(takenDays),
                ["remainingDays"] = Round2(remainingDays),
                ["remainingPct"] = Round1(pct)
            });
        }
    }

    public void LogStoryBuildingEvent(
        float simHour,
        float countdownHour,
        string eventName,
        string buildingId,
        string detail,
        float x,
        float z,
        int npcId = -1)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = eventName,
                ["buildingId"] = buildingId,
                ["npcId"] = npcId,
                ["x"] = Round1(x),
                ["z"] = Round1(z),
                ["detail"] = detail
            });
        }
    }

    public void LogSupermarketEmpty(float simHour, float countdownHour)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            if (_supermarketEmptySimHour.HasValue) return;
            _supermarketEmptySimHour = simHour;

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "supermarket_empty",
                ["remainingDays"] = 0.0
            });
        }
    }

    public void LogHelipad(
        float simHour,
        float countdownHour,
        string action,
        int actorId,
        string actorName,
        float fuelPct,
        bool inspected,
        EvacAircraftState state,
        int boardedCount,
        int departedCount,
        string reason = "")
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "helipad",
                ["action"] = action,
                ["actorId"] = actorId,
                ["actorName"] = actorName,
                ["fuelPct"] = Round1(fuelPct),
                ["inspected"] = inspected,
                ["state"] = state.ToString(),
                ["boardedCount"] = boardedCount,
                ["departedCount"] = departedCount,
                ["reason"] = reason
            });
        }
    }

    public void LogDisasterBurst(
        float simHour,
        float countdownHour,
        string disasterName,
        float overallProgressRatio,
        float mitigationPercent,
        float hazardIntensityScale)
    {
        lock (_ioLock)
        {
            if (_finalized || _disasterBurstLogged) return;
            _disasterBurstLogged = true;
            UpdateTimeAnchor(simHour, countdownHour);
            if (!_preDisasterRealMinutes.HasValue)
                _preDisasterRealMinutes = Math.Max(0.0, (_clock.Elapsed.TotalSeconds - _runStartElapsedSec) / 60.0);

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "disaster_burst",
                ["disasterName"] = disasterName,
                ["overallProgressRatio"] = Round4(overallProgressRatio),
                ["mitigationPercent"] = Round1(mitigationPercent),
                ["hazardIntensityScale"] = Round3(hazardIntensityScale)
            });
        }
    }

    public void LogAnomaly(
        float simHour,
        float countdownHour,
        string category,
        string message,
        string detail = "")
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "anomaly",
                ["category"] = category,
                ["message"] = message,
                ["detail"] = detail
            });
        }
    }

    public void LogSabotage(
        float simHour,
        float countdownHour,
        int actorId,
        string actorName,
        string motive,
        string kind,
        string targetSummary,
        bool witnessed,
        int witnessCount,
        string reason)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "sabotage",
                ["actorId"] = actorId,
                ["actorName"] = actorName,
                ["motive"] = motive,
                ["kind"] = kind,
                ["target"] = targetSummary,
                ["witnessed"] = witnessed,
                ["witnessCount"] = witnessCount,
                ["reason"] = reason
            });
        }
    }

    /// <summary>
    /// 排障诊断埋点：记录真实内奸每次思考回合是否吐出 sabotageAction、目标类型及是否被引擎规则拦截（含具体拒因）
    /// </summary>
    public void LogSaboteurTurn(
        float simHour,
        float countdownHour,
        int actorId,
        string actorName,
        bool emittedSabotage,
        string kind,
        bool executed,
        string rejectedReason)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            _saboteurTurnsLogged++;
            if (emittedSabotage) _saboteurTurnsEmitted++;
            if (emittedSabotage && !executed) _saboteurTurnsRejected++;

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "saboteur_turn",
                ["actorId"] = actorId,
                ["actorName"] = actorName,
                ["emittedSabotage"] = emittedSabotage,
                ["kind"] = string.IsNullOrWhiteSpace(kind) ? null : kind,
                ["executed"] = executed,
                ["rejectedReason"] = string.IsNullOrWhiteSpace(rejectedReason) ? null : rejectedReason
            });
        }
    }

    public void LogPovArcBeat(
        float simHour,
        float countdownHour,
        int bearerNpcId,
        string bearerName,
        Narrative.ProtagonistArcState arc,
        Narrative.ArcBeat beat)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "pov_arc_beat",
                ["eventId"] = beat.EventId,
                ["bearerNpcId"] = bearerNpcId,
                ["bearerName"] = bearerName,
                ["kind"] = beat.Kind.ToString(),
                ["stage"] = beat.StageAfter.ToString(),
                ["isReversal"] = beat.IsReversal,
                ["resolve"] = arc.Resolve,
                ["empathy"] = arc.Empathy,
                ["trustInCity"] = arc.TrustInCity,
                ["summary"] = beat.Summary
            });
        }
    }

    public void LogTorchRelay(
        float simHour,
        float countdownHour,
        Narrative.TorchRelayRecord relay)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "torch_relay",
                ["fromGeneration"] = relay.FromGeneration,
                ["toGeneration"] = relay.ToGeneration,
                ["fromNpcId"] = relay.FromNpcId,
                ["fromNpcName"] = relay.FromNpcName,
                ["deathCause"] = relay.DeathCauseLabel,
                ["toNpcId"] = relay.ToNpcId,
                ["toNpcName"] = relay.ToNpcName,
                ["inheritedClueCount"] = relay.InheritedClueCount,
                ["relayReason"] = relay.RelayReason
            });
        }
    }

    /// <summary>
    /// 记录跨代遗物唤醒事件至 .jsonl（与 highlight_extractor.py 的 relic_awakened 类别对齐，不改动 41 列 CSV）。
    /// </summary>
    public void LogRelicAwakened(
        float simHour,
        float countdownHour,
        Broadcast.RelicAwakeningBanner banner)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "relic_awakened",
                ["relicId"] = banner.RelicId,
                ["sourceGeneration"] = banner.SourceGeneration,
                ["carrier"] = banner.CarrierLabel,
                ["discovererNpcId"] = banner.DiscovererNpcId,
                ["discovererName"] = banner.DiscovererName,
                ["summary"] = banner.SummaryText,
                ["x"] = Round2(banner.WorldX),
                ["z"] = Round2(banner.WorldZ)
            });
        }
    }

    public void LogDisasterOnset(
        float simHour,
        float countdownHour,
        string state,
        string family,
        string title,
        float focusX,
        float focusZ,
        bool isMitigated)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "disaster_onset",
                ["state"] = state,
                ["family"] = family,
                ["title"] = title,
                ["x"] = Round2(focusX),
                ["z"] = Round2(focusZ),
                ["mitigated"] = isMitigated
            });
        }
    }

    public void LogKaijuSpawn(float simHour, float countdownHour, int kaijuId, string archetypeName, float x, float z, float targetHeightMeters)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "kaiju_spawn",
                ["kaijuId"] = kaijuId,
                ["archetype"] = archetypeName,
                ["x"] = Round2(x),
                ["z"] = Round2(z),
                ["heightMeters"] = Round2(targetHeightMeters)
            });
        }
    }

    public void LogKaijuAbility(float simHour, float countdownHour, int kaijuId, string archetypeName, string detail, float x, float z)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "kaiju_ability",
                ["kaijuId"] = kaijuId,
                ["archetype"] = archetypeName,
                ["detail"] = detail,
                ["x"] = Round2(x),
                ["z"] = Round2(z)
            });
        }
    }

    public void LogKaijuRetreat(float simHour, float countdownHour, int kaijuId, string archetypeName, string detail)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "kaiju_retreat",
                ["kaijuId"] = kaijuId,
                ["archetype"] = archetypeName,
                ["detail"] = detail
            });
        }
    }

    public void LogAccusation(
        float simHour,
        float countdownHour,
        int accuserId,
        string accuserName,
        int targetId,
        string targetName,
        int voteWeight,
        int totalVotes,
        bool targetWasRealSaboteur,
        string reason)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "accusation",
                ["accuserId"] = accuserId,
                ["accuserName"] = accuserName,
                ["targetId"] = targetId,
                ["targetName"] = targetName,
                ["voteWeight"] = voteWeight,
                ["totalVotes"] = totalVotes,
                ["targetWasRealSaboteur"] = targetWasRealSaboteur,
                ["reason"] = reason
            });
        }
    }

    public void LogLiveGift(
        float simHour,
        float countdownHour,
        string side,
        string tier,
        string code,
        string maskedNickname,
        int targetNpcId,
        string summary)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            LiveMode = true;
            UpdateTimeAnchor(simHour, countdownHour);
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "live_gift",
                ["side"] = side,
                ["tier"] = tier,
                ["code"] = code,
                ["viewer"] = maskedNickname,
                ["targetNpcId"] = targetNpcId,
                ["summary"] = summary
            });
        }
    }

    public void LogExpulsion(
        float simHour,
        float countdownHour,
        int targetId,
        string targetName,
        bool targetWasRealSaboteur,
        string motive,
        int totalVotes,
        bool removedFromShelter,
        bool removedFromHelipad,
        bool toolConfiscated,
        int cluesDiscredited)
    {
        lock (_ioLock)
        {
            if (_finalized) return;
            UpdateTimeAnchor(simHour, countdownHour);

            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(simHour),
                ["countdownHour"] = Round2(countdownHour),
                ["event"] = "expulsion",
                ["targetId"] = targetId,
                ["targetName"] = targetName,
                ["targetWasRealSaboteur"] = targetWasRealSaboteur,
                ["motive"] = motive,
                ["totalVotes"] = totalVotes,
                ["removedFromShelter"] = removedFromShelter,
                ["removedFromHelipad"] = removedFromHelipad,
                ["toolConfiscated"] = toolConfiscated,
                ["cluesDiscredited"] = cluesDiscredited
            });
        }
    }

    /// <summary>
    /// 终局或手动中止落盘：写入 run_end JSONL 事件与 runs_summary.csv 汇总行（幂等防重；手动中止且 0 次思考则不写空行 CSV）
    /// </summary>
    public bool FinalizeRun(
        SimulationEngine engine,
        bool manualAbort,
        string? disasterTitleOverride = null)
    {
        lock (_ioLock)
        {
            if (_finalized) return false;

            int totalAiDecisions = Math.Max(_totalAiDecisionsLogged, engine.TotalAiDecisionsCount);
            if (manualAbort && totalAiDecisions < 1)
            {
                _finalized = true;
                return false;
            }

            _finalized = true;
            UpdateTimeAnchor(engine.ElapsedSimHours, engine.RemainingCountdownHours);

            double totalRealMinutes = Math.Max(0.0, (_clock.Elapsed.TotalSeconds - _runStartElapsedSec) / 60.0);
            double preDisasterRealMinutes = _preDisasterRealMinutes ?? totalRealMinutes;

            var report = engine.GenerateReport();
            string disasterTitle = !string.IsNullOrWhiteSpace(disasterTitleOverride)
                ? disasterTitleOverride.Trim()
                : (!string.IsNullOrWhiteSpace(_disasterTitle) ? _disasterTitle : report.DisasterSummary);
            string complexityTier = !string.IsNullOrWhiteSpace(_complexityTier)
                ? _complexityTier
                : ResolveComplexityTier(engine);

            string endReason = manualAbort
                ? "ManualAbort"
                : report.EndState switch
                {
                    SimulationEndState.DisasterAvertedVictory => "PreDisasterResolved",
                    SimulationEndState.SurvivorsVictory => "DisasterSurvived",
                    SimulationEndState.DisasterVictory => "Extinction",
                    _ => report.Survivors <= 0 ? "Extinction" : "ManualAbort"
                };

            int population = report.TotalPopulation > 0 ? report.TotalPopulation : engine.Agents.Count;
            double avgDecisionsPerAgent = population > 0 ? totalAiDecisions / (double)population : 0.0;
            double usedBudgetRatio = engine.PreDisasterThoughtBudget > 0
                ? Math.Clamp(engine.PreDisasterThoughtsCompleted / (double)engine.PreDisasterThoughtBudget, 0.0, 1.0)
                : 0.0;
            double avgTtftSec = _ttftCount > 0 ? _ttftSumSec / _ttftCount : 0.0;
            double avgGenSec = _genCount > 0 ? _genSumSec / _genCount : 0.0;

            float hazardScale = ResolveEffectiveHazardScale(engine);
            int crisisResolved = engine.CrisisPlan?.SolvedStepCount ?? report.CrisisSolvedSteps;
            int crisisTotal = engine.CrisisPlan?.TotalStepCount ?? report.CrisisTotalSteps;
            int newRelics = engine.LastRelicSettlement?.TotalCreatedThisRun ?? engine.CurrentRunCreatedRelics.Count;
            int catalogedTotal = engine.RelicBank?.CatalogedCount ?? 0;
            int helipadEvacCount = engine.Helipad.DepartedNpcIds.Count;
            string emptyHourStr = _supermarketEmptySimHour.HasValue
                ? _supermarketEmptySimHour.Value.ToString("F2", CultureInfo.InvariantCulture)
                : string.Empty;

            int saboteurCount = engine.Agents.Count(a => a.IsSaboteur);
            int sabotageExecuted = engine.SabotageHistory.Count;
            int accusationCount = engine.AccusationHistory.Count;
            int saboteursExpelled = engine.Agents.Count(a => a.IsSaboteur && a.IsExposedOrExpelled);
            int innocentsExpelled = engine.Agents.Count(a => !a.IsSaboteur && a.IsExposedOrExpelled);
            string saboteurModeStr = engine.Config.SaboteurMode.ToString();

            double p95LatencySec = ComputePercentile(_latencySamplesSec, 0.95);
            double cacheHitRatePct = _inputTokensSum > 0 ? Math.Clamp(_cachedTokensSum * 100.0 / _inputTokensSum, 0.0, 100.0) : 0.0;
            double retryRatePct = totalAiDecisions > 0 ? _retryCountSum * 100.0 / totalAiDecisions : 0.0;
            int minNpcDecisions = 0, maxNpcDecisions = 0;
            double top3DispatchSharePct = 0.0;
            if (_npcDispatchCounts.Count > 0)
            {
                var sorted = _npcDispatchCounts.Values.OrderByDescending(v => v).ToArray();
                maxNpcDecisions = sorted[0];
                minNpcDecisions = sorted[^1];
                int sumAll = sorted.Sum();
                int sumTop3 = sorted.Take(3).Sum();
                top3DispatchSharePct = sumAll > 0 ? sumTop3 * 100.0 / sumAll : 0.0;
            }

            // 先写 JSONL 终局事件
            AppendJsonlUnlocked(new Dictionary<string, object?>
            {
                ["ts"] = NowIso(),
                ["simHour"] = Round2(engine.ElapsedSimHours),
                ["countdownHour"] = Round2(engine.RemainingCountdownHours),
                ["event"] = "run_end",
                ["runId"] = RunId,
                ["endReason"] = endReason,
                ["model"] = _modelName,
                ["providerMode"] = _providerMode,
                ["promptSha256"] = PromptSha256,
                ["seed"] = engine.Config.Seed,
                ["population"] = population,
                ["generation"] = engine.GenerationNumber,
                ["disasterTitle"] = disasterTitle,
                ["complexityTier"] = complexityTier,
                ["preDisasterRealMinutes"] = Round3(preDisasterRealMinutes),
                ["totalRealMinutes"] = Round3(totalRealMinutes),
                ["totalAiDecisions"] = totalAiDecisions,
                ["avgDecisionsPerAgent"] = Round2(avgDecisionsPerAgent),
                ["usedPreDisasterThoughtBudgetRatio"] = Round4(usedBudgetRatio),
                ["avgTtftSec"] = Round3(avgTtftSec),
                ["avgGenSec"] = Round3(avgGenSec),
                ["p95LatencySec"] = Round3(p95LatencySec),
                ["inputTokensTotal"] = _inputTokensSum,
                ["outputTokensTotal"] = _outputTokensSum,
                ["cachedTokensTotal"] = _cachedTokensSum,
                ["cacheHitRatePct"] = Round2(cacheHitRatePct),
                ["retryCountTotal"] = _retryCountSum,
                ["retryRatePct"] = Round2(retryRatePct),
                ["maxDeadAirSec"] = Round2(_maxDeadAirSec),
                ["top3DispatchSharePct"] = Round2(top3DispatchSharePct),
                ["minNpcDecisions"] = minNpcDecisions,
                ["maxNpcDecisions"] = maxNpcDecisions,
                ["crisisEvalCalls"] = engine.CrisisEvalCallsCount,
                ["crisisEvalSkipped"] = engine.CrisisEvalSkippedCount,
                ["circuitBreakCount"] = _circuitBreakCount,
                ["malformedJsonCount"] = _malformedJsonCount,
                ["crisisStepsResolved"] = crisisResolved,
                ["crisisTotalSteps"] = crisisTotal,
                ["hazardIntensityScale"] = Round3(hazardScale),
                ["supermarketInitDays"] = Round1(engine.SupermarketInitialStockDays),
                ["supermarketRemainingDays"] = Round1(engine.SupermarketStockDays),
                ["supermarketEmptySimHour"] = _supermarketEmptySimHour.HasValue ? Round2(_supermarketEmptySimHour.Value) : null,
                ["helipadFinalFuelPct"] = Round1(engine.Helipad.FuelPercent),
                ["helipadInspected"] = engine.Helipad.IsInspected,
                ["helipadState"] = engine.Helipad.State.ToString(),
                ["helipadEvacuatedCount"] = helipadEvacCount,
                ["survivedCount"] = report.Survivors,
                ["survivalRatePct"] = Round2(report.SurvivalRatePercent),
                ["newRelicsCount"] = newRelics,
                ["catalogedRelicsTotal"] = catalogedTotal,
                ["saboteurMode"] = saboteurModeStr,
                ["saboteurCount"] = saboteurCount,
                ["sabotageExecuted"] = sabotageExecuted,
                ["saboteurTurnsLogged"] = _saboteurTurnsLogged,
                ["saboteurTurnsEmitted"] = _saboteurTurnsEmitted,
                ["saboteurTurnsRejected"] = _saboteurTurnsRejected,
                ["accusationCount"] = accusationCount,
                ["saboteursExpelled"] = saboteursExpelled,
                ["innocentsExpelled"] = innocentsExpelled,
                ["nonEmptyCrisisActionCount"] = _nonEmptyCrisisActionCount,
                ["crisisEvalSkipReasons"] = _crisisEvalSkipReasons.Count > 0 ? new Dictionary<string, int>(_crisisEvalSkipReasons) : null,
                ["povArchetype"] = Narrative.ProtagonistArchetypeSpec.ToEnvKey(engine.Torch.RequestedArchetype),
                ["torchRelayCount"] = engine.Torch.Relays.Count,
                ["torchFinalGeneration"] = engine.Torch.IsActive || engine.Torch.RequestedArchetype != Narrative.ProtagonistArchetype.None ? engine.Torch.CurrentGeneration : 0,
                ["torchSurvived"] = engine.Torch.DidBearerSurvive(engine)
            });

            // 再组装 40 列 CSV 数据行
            string[] rowValues =
            {
                RunId,
                NowIso(),
                _modelName,
                _providerMode,
                population.ToString(CultureInfo.InvariantCulture),
                engine.GenerationNumber.ToString(CultureInfo.InvariantCulture),
                disasterTitle,
                complexityTier,
                endReason,
                preDisasterRealMinutes.ToString("F3", CultureInfo.InvariantCulture),
                totalRealMinutes.ToString("F3", CultureInfo.InvariantCulture),
                totalAiDecisions.ToString(CultureInfo.InvariantCulture),
                avgDecisionsPerAgent.ToString("F2", CultureInfo.InvariantCulture),
                usedBudgetRatio.ToString("F4", CultureInfo.InvariantCulture),
                avgTtftSec.ToString("F3", CultureInfo.InvariantCulture),
                avgGenSec.ToString("F3", CultureInfo.InvariantCulture),
                engine.CrisisEvalCallsCount.ToString(CultureInfo.InvariantCulture),
                engine.CrisisEvalSkippedCount.ToString(CultureInfo.InvariantCulture),
                _circuitBreakCount.ToString(CultureInfo.InvariantCulture),
                _malformedJsonCount.ToString(CultureInfo.InvariantCulture),
                crisisResolved.ToString(CultureInfo.InvariantCulture),
                crisisTotal.ToString(CultureInfo.InvariantCulture),
                hazardScale.ToString("F3", CultureInfo.InvariantCulture),
                engine.SupermarketInitialStockDays.ToString("F1", CultureInfo.InvariantCulture),
                engine.SupermarketStockDays.ToString("F1", CultureInfo.InvariantCulture),
                emptyHourStr,
                engine.Helipad.FuelPercent.ToString("F1", CultureInfo.InvariantCulture),
                engine.Helipad.IsInspected ? "true" : "false",
                engine.Helipad.State.ToString(),
                helipadEvacCount.ToString(CultureInfo.InvariantCulture),
                report.Survivors.ToString(CultureInfo.InvariantCulture),
                report.SurvivalRatePercent.ToString("F2", CultureInfo.InvariantCulture),
                newRelics.ToString(CultureInfo.InvariantCulture),
                catalogedTotal.ToString(CultureInfo.InvariantCulture),
                saboteurModeStr,
                saboteurCount.ToString(CultureInfo.InvariantCulture),
                sabotageExecuted.ToString(CultureInfo.InvariantCulture),
                accusationCount.ToString(CultureInfo.InvariantCulture),
                saboteursExpelled.ToString(CultureInfo.InvariantCulture),
                innocentsExpelled.ToString(CultureInfo.InvariantCulture),
                LiveMode ? "true" : "false"
            };

            string csvRow = string.Join(",", rowValues.Select(EscapeCsv));
            WriteCsvRowWithFallbackUnlocked(csvRow);
            return true;
        }
    }

    public static float ResolveEffectiveHazardScale(SimulationEngine engine)
    {
        if (engine.Disasters == null || engine.Disasters.Count == 0) return 1.0f;
        float minScale = float.MaxValue;
        for (int i = 0; i < engine.Disasters.Count; i++)
            minScale = MathF.Min(minScale, engine.Disasters[i].HazardIntensityScale);
        return float.IsFinite(minScale) && minScale < float.MaxValue ? minScale : 1.0f;
    }

    private static string ResolveComplexityTier(SimulationEngine engine)
    {
        if (engine.CrisisPlan != null)
            return engine.CrisisPlan.DifficultySpec.TierLabel;
        return CrisisComplexityCalculator.Evaluate(engine.Disasters).TierLabel;
    }

    private void WriteCsvRowWithFallbackUnlocked(string csvRow)
    {
        string headerLine = string.Join(",", SummaryCsvHeaders.Select(EscapeCsv));
        try
        {
            EnsureDirectorySafe();
            AppendCsvLineToPath(SummaryCsvPath, headerLine, csvRow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 若 runs_summary.csv 被 Excel 等程序独占锁定，降级写入独立 fallback 文件，绝不抛异常阻断结算
            string fallbackPath = Path.Combine(LogDirectory, $"runs_summary_fallback_{RunId}.csv");
            try
            {
                EnsureDirectorySafe();
                AppendCsvLineToPath(fallbackPath, headerLine, csvRow);
                LastFallbackCsvPath = fallbackPath;
                _warningSink($"[RunTelemetryLogger] {SummaryCsvFileName} 写入失败（可能正被 Excel 占用：{ex.Message}），已自动降级写入 {fallbackPath}");
            }
            catch (Exception fallbackEx)
            {
                _warningSink($"[RunTelemetryLogger] 降级 CSV 写入亦失败：{fallbackEx.Message}");
            }
        }
        catch (Exception ex)
        {
            _warningSink($"[RunTelemetryLogger] CSV 写入异常：{ex.Message}");
        }
    }

    private static void AppendCsvLineToPath(string path, string headerLine, string dataLine)
    {
        using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        bool isEmpty = fs.Length == 0;
        if (isEmpty)
        {
            using var writer = new StreamWriter(fs, Utf8WithBom);
            writer.WriteLine(headerLine);
            writer.WriteLine(dataLine);
            writer.Flush();
            return;
        }

        // 向后兼容旧版 34 列 runs_summary.csv：若既有表头列数少于当前 40 列，原地无损补齐表头与历史行空列后再追加新行
        string existingText;
        using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true))
        {
            existingText = reader.ReadToEnd();
        }

        var existingRows = ParseCsvRows(existingText);
        if (existingRows.Count > 0 && existingRows[0].Count < SummaryCsvHeaders.Length)
        {
            int targetCols = SummaryCsvHeaders.Length;
            fs.SetLength(0);
            fs.Seek(0, SeekOrigin.Begin);
            using var rewrite = new StreamWriter(fs, Utf8WithBom);
            rewrite.WriteLine(headerLine);
            for (int r = 1; r < existingRows.Count; r++)
            {
                var row = existingRows[r];
                while (row.Count < targetCols)
                    row.Add(string.Empty);
                rewrite.WriteLine(string.Join(",", row.Select(EscapeCsv)));
            }
            rewrite.WriteLine(dataLine);
            rewrite.Flush();
            return;
        }

        fs.Seek(0, SeekOrigin.End);
        using var appendWriter = new StreamWriter(fs, Utf8NoBom);
        appendWriter.WriteLine(dataLine);
        appendWriter.Flush();
    }

    private static List<List<string>> ParseCsvRows(string text)
    {
        var rows = new List<List<string>>();
        if (string.IsNullOrEmpty(text)) return rows;
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                if (row.Count > 1 || !string.IsNullOrEmpty(row[0]))
                    rows.Add(row);
                row = new List<string>();
            }
            else
            {
                field.Append(c);
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            if (row.Count > 1 || !string.IsNullOrEmpty(row[0]))
                rows.Add(row);
        }
        return rows;
    }

    private void AppendJsonlUnlocked(Dictionary<string, object?> payload)
    {
        try
        {
            EnsureDirectorySafe();
            string line = JsonSerializer.Serialize(payload, JsonlOptions);
            using var fs = new FileStream(JsonlPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            fs.Seek(0, SeekOrigin.End);
            using var writer = new StreamWriter(fs, Utf8NoBom);
            writer.WriteLine(line);
            writer.Flush();
        }
        catch (Exception ex)
        {
            _warningSink($"[RunTelemetryLogger] JSONL 写入异常：{ex.Message}");
        }
    }

    private void EnsureDirectorySafe()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(LogDirectory) && !Directory.Exists(LogDirectory))
                Directory.CreateDirectory(LogDirectory);
        }
        catch (Exception ex)
        {
            _warningSink($"[RunTelemetryLogger] 创建日志目录失败：{ex.Message}");
        }
    }

    private void UpdateTimeAnchor(float simHour, float countdownHour)
    {
        _lastSimHour = simHour;
        _lastCountdownHour = countdownHour;
    }

    private static double ComputePercentile(List<double> samples, double p)
    {
        if (samples.Count == 0) return 0.0;
        var sorted = samples.OrderBy(v => v).ToArray();
        int idx = Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static string NowIso() => DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
    private static double Round1(float v) => Math.Round(v, 1);
    private static double Round2(float v) => Math.Round(v, 2);
    private static double Round2(double v) => Math.Round(v, 2);
    private static double Round3(float v) => Math.Round(v, 3);
    private static double Round3(double v) => Math.Round(v, 3);
    private static double Round4(float v) => Math.Round(v, 4);
    private static double Round4(double v) => Math.Round(v, 4);
}
