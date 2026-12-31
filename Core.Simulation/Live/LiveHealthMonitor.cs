using System.Text;
using System.Text.Json;

namespace Core.Simulation.Live;

/// <summary>
/// 直播高可用健康监控与 Checkpoint 最小快照器（Phase 1 诚实兜底核心）：
/// 1. 超过 OutageThresholdSec（默认 15s）无首字响应时标记断流，输出诚实系统重连提示，严禁伪造 NPC 假台词；
/// 2. SaveCheckpoint / LoadCheckpoint 当前**仅用于崩溃后审计取证与进度快照**，暂不自动执行残局续跑（重启仍开启全新局，避免半残状态污染公平性）。
/// </summary>
public sealed class LiveHealthMonitor
{
    public const double DefaultOutageThresholdSec = 15.0;

    private double _lastFirstTokenAtSec;
    private double _currentClockSec;
    private int _consecutiveFailures;
    private string _lastFailureReason = string.Empty;

    public double OutageThresholdSec { get; set; } = DefaultOutageThresholdSec;
    public bool IsStreamOutage { get; private set; }
    public double SilentDurationSec => Math.Max(0.0, _currentClockSec - _lastFirstTokenAtSec);
    public int ConsecutiveFailures => _consecutiveFailures;
    public string LastFailureReason => _lastFailureReason;
    public bool RequireFallbackToAmbientCam => IsStreamOutage;

    public string HonestOutageBanner => IsStreamOutage
        ? $"[系统连接重连中] 云端大脑已静默 {SilentDurationSec:F0}s，当前仅展示真实沙盘空镜与既定战况（绝不伪造台词）"
        : string.Empty;

    public void Reset(double clockSec = 0.0)
    {
        _currentClockSec = clockSec;
        _lastFirstTokenAtSec = clockSec;
        _consecutiveFailures = 0;
        _lastFailureReason = string.Empty;
        IsStreamOutage = false;
    }

    public void NotifyFirstTokenOrSuccess(double clockSec)
    {
        _currentClockSec = Math.Max(_currentClockSec, clockSec);
        _lastFirstTokenAtSec = _currentClockSec;
        _consecutiveFailures = 0;
        _lastFailureReason = string.Empty;
        IsStreamOutage = false;
    }

    public void NotifyFailure(double clockSec, string reason)
    {
        _currentClockSec = Math.Max(_currentClockSec, clockSec);
        _consecutiveFailures++;
        _lastFailureReason = reason ?? "unknown";
        if (SilentDurationSec >= OutageThresholdSec || _consecutiveFailures >= 3)
            IsStreamOutage = true;
    }

    public void Tick(double clockSec, bool hasPendingStreamRequest)
    {
        _currentClockSec = Math.Max(_currentClockSec, clockSec);
        if (!hasPendingStreamRequest)
        {
            if (_consecutiveFailures < 3 && SilentDurationSec < OutageThresholdSec * 2.0)
                return;
        }
        if (SilentDurationSec >= OutageThresholdSec)
            IsStreamOutage = true;
    }

    public static bool SaveCheckpoint(string filePath, SimulationCheckpoint snapshot)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
            string tmp = filePath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, filePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public static SimulationCheckpoint? LoadCheckpoint(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<SimulationCheckpoint>(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

public sealed record SimulationCheckpoint(
    string RunId,
    DateTimeOffset SavedAt,
    int Seed,
    int Generation,
    int Population,
    string DisasterTitle,
    float ElapsedSimHours,
    float RemainingCountdownHours,
    int AliveCount,
    int CrisisSolvedSteps,
    int CrisisTotalSteps,
    float SupermarketRemainingDays,
    float HelipadFuelPercent,
    bool HelipadInspected);
