using System.Text;
using System.Text.Json;

namespace Core.Simulation.Analytics;

/// <summary>
/// 短视频高光切片自动打标条目（highlights.json，100% 源自真实事件时间戳，严禁伪造！）
/// </summary>
public sealed record HighlightClipTag(
    string RunId,
    string EventType,
    string Title,
    float SimHour,
    double OffsetSec,
    int Severity,
    string EvidenceSummary,
    bool BiographyReel = false,
    int StorySequenceOrder = 0);

/// <summary>
/// 终局人物故事卡快照（供 UI 弹窗与短视频封面图导出使用，证据唯一源自 C# 确定性状态）
/// </summary>
public sealed record StoryCardSnapshot(
    int NpcId,
    string DisplayName,
    string TagLine,
    string OutcomeLabel,
    int CrisisContributions,
    int ToolsCrafted,
    bool IsVeteran,
    bool IsKol,
    string KeyEvidenceLine);

/// <summary>
/// 100 局分层平衡评估汇总结构（Phase 2 Golden Runs / Sweep 验收用）
/// </summary>
public sealed record BalanceSweepSummary(
    int TotalRuns,
    int GrandVictoryCount,
    int SurvivedVictoryCount,
    int HardVictoryCount,
    int ExtinctionCount,
    double AvgSurvivalRatePct,
    double AvgMaxDeadAirSec,
    double AvgSabotagePerSaboteurRun);

/// <summary>
/// JSONL 高光自动打标器、人物故事卡生成器与分层平衡评估器
/// </summary>
public static class HighlightTagger
{
    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// 解析真实 run_*.jsonl 事件并输出可回溯的高光时间戳清单
    /// </summary>
    public static List<HighlightClipTag> TagHighlightsFromJsonl(string jsonlPath, string? runIdFallback = null)
    {
        var tags = new List<HighlightClipTag>();
        if (string.IsNullOrWhiteSpace(jsonlPath) || !File.Exists(jsonlPath))
            return tags;

        DateTimeOffset? runStartTs = null;
        string runId = runIdFallback ?? Path.GetFileNameWithoutExtension(jsonlPath);
        bool hasPovRun = false;
        int bioSeq = 0;

        foreach (string line in File.ReadLines(jsonlPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string evt = root.TryGetProperty("event", out var ep) ? ep.GetString() ?? "" : "";
                float simHour = root.TryGetProperty("simHour", out var sh) && sh.TryGetSingle(out float shv) ? shv : 0f;
                DateTimeOffset? ts = root.TryGetProperty("ts", out var tsp) && DateTimeOffset.TryParse(tsp.GetString(), out var tsv) ? tsv : null;

                if (evt == "run_start")
                {
                    runStartTs = ts;
                    if (root.TryGetProperty("runId", out var rip) && !string.IsNullOrWhiteSpace(rip.GetString()))
                        runId = rip.GetString()!;
                    string povKey = root.TryGetProperty("povArchetype", out var pp) ? pp.GetString() ?? "off" : "off";
                    if (!string.IsNullOrWhiteSpace(povKey) && !string.Equals(povKey, "off", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPovRun = true;
                        bioSeq++;
                        tags.Add(new HighlightClipTag(runId, "pov_opening", "主角登场定妆", simHour, 0.0, 4, $"原型:{povKey}", BiographyReel: true, StorySequenceOrder: bioSeq));
                    }
                    continue;
                }

                double offsetSec = (runStartTs.HasValue && ts.HasValue) ? Math.Max(0.0, (ts.Value - runStartTs.Value).TotalSeconds) : 0.0;

                switch (evt)
                {
                    case "crisis_eval":
                        bool completed = root.TryGetProperty("completed", out var cp) && cp.GetBoolean();
                        bool startedDep = root.TryGetProperty("startedDeployment", out var sd) && sd.GetBoolean();
                        if (completed || startedDep)
                        {
                            string actor = root.TryGetProperty("actorName", out var ap) ? ap.GetString() ?? "市民" : "市民";
                            int stepIdx = root.TryGetProperty("targetStep", out var tp) && tp.TryGetInt32(out int ti) ? ti : 0;
                            tags.Add(new HighlightClipTag(runId, evt, startedDep ? "最终部署启动" : $"攻克步骤 {stepIdx}", simHour, Math.Round(offsetSec, 1), startedDep ? 5 : 4, $"{actor} 达成关键突破"));
                        }
                        break;
                    case "disaster_onset":
                        tags.Add(new HighlightClipTag(runId, evt, "灾难登场瞬间", simHour, Math.Round(offsetSec, 1), 5, "T-0h 视觉撞击帧"));
                        break;
                    case "kaiju_spawn":
                    case "kaiju_retreat":
                        string kName = root.TryGetProperty("archetypeName", out var kn) ? kn.GetString() ?? "巨兽" : "巨兽";
                        tags.Add(new HighlightClipTag(runId, evt, evt == "kaiju_spawn" ? $"{kName} 登场" : $"{kName} 被击退", simHour, Math.Round(offsetSec, 1), 5, kName));
                        break;
                    case "sabotage":
                    case "expulsion":
                        tags.Add(new HighlightClipTag(runId, evt, evt == "expulsion" ? "公决驱逐时刻" : "暗流破坏发生", simHour, Math.Round(offsetSec, 1), 4, evt));
                        break;
                    case "helipad":
                        string act = root.TryGetProperty("action", out var hp) ? hp.GetString() ?? "" : "";
                        if (act is "departed" or "destroyed")
                            tags.Add(new HighlightClipTag(runId, evt, act == "departed" ? "直升机升空撤离" : "停机坪危机迫降", simHour, Math.Round(offsetSec, 1), 5, act));
                        break;
                    case "pov_arc_beat":
                        hasPovRun = true;
                        bool isRev = root.TryGetProperty("isReversal", out var rvp) && rvp.GetBoolean();
                        string stStr = root.TryGetProperty("stage", out var stp) ? stp.GetString() ?? "" : "";
                        if (isRev || stStr == "TurningPoint")
                        {
                            string bSum = root.TryGetProperty("summary", out var bs) ? bs.GetString() ?? "心境转折" : "心境转折";
                            bioSeq++;
                            tags.Add(new HighlightClipTag(runId, "pov_turning_point", isRev ? "心境反转时刻" : "主角心境蜕变", simHour, Math.Round(offsetSec, 1), isRev ? 5 : 4, bSum, BiographyReel: true, StorySequenceOrder: bioSeq));
                        }
                        break;
                    case "torch_relay":
                        hasPovRun = true;
                        string fromN = root.TryGetProperty("fromNpcName", out var fn) ? fn.GetString() ?? "前任" : "前任";
                        string toN = root.TryGetProperty("toNpcName", out var tn) ? tn.GetString() ?? "继承者" : "继承者";
                        bioSeq++;
                        tags.Add(new HighlightClipTag(runId, "torch_relay", $"火种相传：{fromN}→{toN}", simHour, Math.Round(offsetSec, 1), 5, $"{fromN}→{toN}", BiographyReel: true, StorySequenceOrder: bioSeq));
                        break;
                    case "run_end":
                        string endR = root.TryGetProperty("endReason", out var er) ? er.GetString() ?? "" : "";
                        if (hasPovRun)
                        {
                            bioSeq++;
                            tags.Add(new HighlightClipTag(runId, "pov_finale", $"传记终局：{endR}", simHour, Math.Round(offsetSec, 1), 5, endR, BiographyReel: true, StorySequenceOrder: bioSeq));
                        }
                        else
                        {
                            tags.Add(new HighlightClipTag(runId, evt, $"终局结算：{endR}", simHour, Math.Round(offsetSec, 1), 5, endR));
                        }
                        break;
                }
            }
            catch (JsonException) { }
        }

        return tags;
    }

    public static bool WriteHighlightsJson(string outputPath, IReadOnlyList<HighlightClipTag> clips)
    {
        try
        {
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(outputPath, JsonSerializer.Serialize(clips, WriteOpts), new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static List<StoryCardSnapshot> BuildStoryCards(SimulationEngine engine, int maxCards = 4)
    {
        return engine.Agents
            .OrderByDescending(a => (a.CrisisContributionsCount * 20) + (a.IsKol ? 18 : 0) + (a.VeteranLessons.Count > 0 ? 15 : 0) + (a.IsAlive ? 10 : 0) + (a.HasEscapedRegion ? 8 : 0))
            .Take(Math.Max(1, maxCards))
            .Select(a =>
            {
                string deathLabel = !string.IsNullOrWhiteSpace(a.CustomDeathCauseLabel) ? a.CustomDeathCauseLabel : a.CauseOfDeath.ToString();
                string outcome = !a.IsAlive ? $"遇难（{deathLabel}）"
                    : a.HasEscapedRegion ? "乘机脱离"
                    : a.ShelteredInId.HasValue ? "地堡生还"
                    : "坚守生还";
                string tag = a.IsSaboteur ? "暗流潜伏者"
                    : a.CrisisContributionsCount > 0 ? "破局功臣"
                    : a.VeteranLessons.Count > 0 ? "跨世老兵"
                    : a.IsKol ? "社区领袖"
                    : "独立求生者";
                string evidence = a.Memories.Count > 0 ? a.Memories[0].Summary : "无关键异动记录";
                return new StoryCardSnapshot(
                    a.Id, $"{a.Occupation}{a.Name}", tag, outcome,
                    a.CrisisContributionsCount, a.EquippedTool != null ? 1 : 0,
                    a.VeteranLessons.Count > 0, a.IsKol, evidence);
            })
            .ToList();
    }

    public static BalanceSweepSummary SummarizeSweep(IReadOnlyList<(SimulationEndState EndState, double SurvivalPct, double MaxDeadAirSec, bool HasSaboteur, int SabotageCount)> runs)
    {
        if (runs.Count == 0)
            return new BalanceSweepSummary(0, 0, 0, 0, 0, 0, 0, 0);

        int grand = runs.Count(r => r.EndState == SimulationEndState.DisasterAvertedVictory);
        int survived = runs.Count(r => r.EndState == SimulationEndState.SurvivorsVictory && r.SurvivalPct >= 40.0);
        int hard = runs.Count(r => r.EndState == SimulationEndState.SurvivorsVictory && r.SurvivalPct < 40.0);
        int ext = runs.Count(r => r.EndState == SimulationEndState.DisasterVictory);
        var sabRuns = runs.Where(r => r.HasSaboteur).ToList();
        double avgSab = sabRuns.Count > 0 ? sabRuns.Average(r => r.SabotageCount) : 0.0;
        return new BalanceSweepSummary(
            runs.Count, grand, survived, hard, ext,
            Math.Round(runs.Average(r => r.SurvivalPct), 2),
            Math.Round(runs.Average(r => r.MaxDeadAirSec), 2),
            Math.Round(avgSab, 2));
    }
}
