using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Core.Simulation.Agents;

namespace Core.Simulation.Analytics;

/// <summary>
/// 单局灾难演化过程中的关键流程日志节点（构成资料馆可学习案例的完整时间线）
/// </summary>
public sealed class ArchiveTimelineStep
{
    public float SimHour { get; set; }
    public float RemainingCountdownHours { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;

    public string FormatTimeLabel() =>
        RemainingCountdownHours >= 0f
            ? $"T-{RemainingCountdownHours:F1}h"
            : $"T+{MathF.Abs(RemainingCountdownHours):F1}h";
}

/// <summary>
/// 存入「城市抗灾资料馆」的单卷历代高存活典范流程档案（供后续轮次 AI 自主前往资料馆查阅学习）
/// </summary>
public sealed class DisasterCaseRecord
{
    public string CaseId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ArchivedAtUtc { get; set; } = string.Empty;
    public int Seed { get; set; }
    public string DisasterType { get; set; } = string.Empty;
    public int TotalPopulation { get; set; }
    public int Survivors { get; set; }
    public float SurvivalRatePercent { get; set; }
    public int SafeZoneSurvivors { get; set; }
    public string StrategyComparison { get; set; } = string.Empty;
    public string WinningFactionSummary { get; set; } = string.Empty;
    public string MainDeathWarning { get; set; } = string.Empty;
    public List<string> EffectiveTools { get; set; } = new();
    public List<string> KeyLessons { get; set; } = new();
    public List<ArchiveTimelineStep> TimelineSteps { get; set; } = new();
    public int TimesStudiedByAi { get; set; }
}

/// <summary>
/// 单局结束尝试归档至资料馆的结果反馈
/// </summary>
public sealed record ArchiveSaveOutcome(
    bool Archived,
    string Reason,
    DisasterCaseRecord? Record);

/// <summary>
/// 跨局持久化「城市抗灾资料馆（Disaster Archive Library）」：
/// - 每局结束后自动提取高存活轮次的完整演化流程、有效工具、策略对比与致命教训；
/// - 按灾难类型优胜劣汰，保留存活率最高的 Top 3 典范卷宗（总馆藏上限 18 卷），越演越聪明；
/// - 为前往资料馆学习的 AI 生成精炼的 8K 友好研读笔记，驱动文明跨代自主进化。
/// </summary>
public sealed class DisasterArchiveLibrary
{
    private const int MaxCasesPerDisaster = 3;
    private const int MaxTotalCases = 18;
    private const float HighSurvivalThresholdPercent = 30.0f;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _sync = new();
    private readonly List<DisasterCaseRecord> _cases = new();

    public string? StoragePath { get; private set; }

    public int Count
    {
        get { lock (_sync) return _cases.Count; }
    }

    public IReadOnlyList<DisasterCaseRecord> GetAllCasesSnapshot()
    {
        lock (_sync)
        {
            return _cases
                .OrderByDescending(c => c.SurvivalRatePercent)
                .ThenByDescending(c => c.ArchivedAtUtc, StringComparer.Ordinal)
                .ToList();
        }
    }

    public static DisasterArchiveLibrary LoadOrCreate(string storagePath)
    {
        var lib = new DisasterArchiveLibrary { StoragePath = storagePath };
        try
        {
            if (File.Exists(storagePath))
            {
                string json = File.ReadAllText(storagePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<List<DisasterCaseRecord>>(json, JsonOptions);
                if (loaded != null)
                {
                    lock (lib._sync)
                    {
                        lib._cases.Clear();
                        lib._cases.AddRange(loaded.Where(c => c != null && !string.IsNullOrWhiteSpace(c.DisasterType)));
                    }
                }
            }
        }
        catch (IOException)
        {
            // 文件不可读时以空资料馆启动，避免影响主流程
        }
        catch (JsonException)
        {
            // 历史文件损坏时自动重置为空馆藏
        }

        return lib;
    }

    public void SaveToDisk()
    {
        if (string.IsNullOrWhiteSpace(StoragePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(StoragePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string json;
            lock (_sync)
            {
                json = JsonSerializer.Serialize(_cases, JsonOptions);
            }
            File.WriteAllText(StoragePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (IOException)
        {
            // 磁盘只读或临时占用时静默忽略，不中断模拟
        }
    }

    /// <summary>
    /// 在单局结束后自动评估并归档高存活流程案例（同类灾难按存活率降序保留最优 Top 3）
    /// </summary>
    public ArchiveSaveOutcome TryArchiveRun(SurvivalReport report, IReadOnlyList<ArchiveTimelineStep> timelineSteps)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.TotalPopulation <= 0)
            return new ArchiveSaveOutcome(false, "空人口局不归档", null);

        string disasterKey = string.IsNullOrWhiteSpace(report.DisasterSummary) ? "未知灾难" : report.DisasterSummary.Trim();
        float rate = report.SurvivalRatePercent;

        lock (_sync)
        {
            var sameType = _cases
                .Where(c => string.Equals(c.DisasterType, disasterKey, StringComparison.Ordinal))
                .OrderByDescending(c => c.SurvivalRatePercent)
                .ToList();

            bool qualifies = false;
            string reason;

            if (report.Survivors <= 0)
            {
                // 全灭局仅在该灾难尚无任何历史记录时作为反面教训暂存，一旦有幸存局立即被顶替
                if (sameType.Count == 0)
                {
                    qualifies = true;
                    reason = "尚无该灾难历史卷宗，暂存为反面警示案卷待后续高存活局刷新";
                }
                else
                {
                    reason = "本局全员覆灭且馆内已有更佳档案，未收入典范";
                }
            }
            else if (sameType.Count < MaxCasesPerDisaster)
            {
                qualifies = true;
                reason = rate >= HighSurvivalThresholdPercent
                    ? $"高存活典范（{rate:F1}%）已收入资料馆"
                    : $"本局存活 {rate:F1}%，已收录为该灾难初期参考案卷";
            }
            else
            {
                float lowestSame = sameType[^1].SurvivalRatePercent;
                if (rate > lowestSame + 0.5f || (rate >= HighSurvivalThresholdPercent && rate >= lowestSame))
                {
                    qualifies = true;
                    reason = $"刷新该灾难高存活纪录（{rate:F1}% > 旧档 {lowestSame:F1}%），晋级替换低分旧卷";
                }
                else
                {
                    reason = $"本局存活 {rate:F1}% 未超过馆内同类前 {MaxCasesPerDisaster} 典范（最低 {lowestSame:F1}%）";
                }
            }

            if (!qualifies)
                return new ArchiveSaveOutcome(false, reason, null);

            var record = BuildCaseRecord(report, disasterKey, timelineSteps);
            _cases.Add(record);

            // 按灾难类型裁剪只留 Top 3 最高存活案例
            var updatedSame = _cases
                .Where(c => string.Equals(c.DisasterType, disasterKey, StringComparison.Ordinal))
                .OrderByDescending(c => c.SurvivalRatePercent)
                .ThenByDescending(c => c.ArchivedAtUtc, StringComparer.Ordinal)
                .ToList();
            for (int i = MaxCasesPerDisaster; i < updatedSame.Count; i++)
                _cases.Remove(updatedSame[i]);

            // 控制全馆总卷宗上限，避免无限增长
            if (_cases.Count > MaxTotalCases)
            {
                var worst = _cases
                    .OrderBy(c => c.SurvivalRatePercent)
                    .ThenBy(c => c.ArchivedAtUtc, StringComparer.Ordinal)
                    .Take(_cases.Count - MaxTotalCases)
                    .ToList();
                foreach (var w in worst) _cases.Remove(w);
            }

            SaveToDisk();
            return new ArchiveSaveOutcome(true, reason, record);
        }
    }

    /// <summary>
    /// 生成注入全城 AI 上下文的极简资料馆目录提示（控制在 ~45 字内，严格守护 8K 上下文预算）
    /// </summary>
    public string? GetCatalogHintForDisaster(string disasterName)
    {
        lock (_sync)
        {
            if (_cases.Count == 0) return null;
            var best = FindBestMatchingCaseLocked(disasterName);
            if (best == null) return null;
            string matchTag = string.Equals(best.DisasterType, disasterName, StringComparison.Ordinal) ? "同类典范" : "跨灾参考";
            return $"城中抗灾资料馆存有{Count}卷历代记录({matchTag}《{best.Title}》存活{best.SurvivalRatePercent:F0}%)，可设targetIntent=library前往研读";
        }
    }

    /// <summary>
    /// 当 AI 真正走到城市抗灾资料馆时调用：检索最佳历史典范流程，生成精炼研读笔记（约 120~160 字）并累加借阅数
    /// </summary>
    public bool TryBorrowStudyBrief(string disasterName, out string caseTitle, out string studyBrief)
    {
        caseTitle = string.Empty;
        studyBrief = string.Empty;

        lock (_sync)
        {
            var best = FindBestMatchingCaseLocked(disasterName);
            if (best == null) return false;

            best.TimesStudiedByAi++;
            caseTitle = best.Title;

            var sb = new StringBuilder(220);
            sb.Append($"《{best.Title}》({best.DisasterType},存活{best.Survivors}/{best.TotalPopulation}={best.SurvivalRatePercent:F0}%,安全区{best.SafeZoneSurvivors}人)。");
            if (!string.IsNullOrWhiteSpace(best.StrategyComparison))
                sb.Append(best.StrategyComparison).Append('。');
            if (best.EffectiveTools.Count > 0)
                sb.Append("管用工具:").Append(string.Join("、", best.EffectiveTools.Take(2))).Append('。');
            if (!string.IsNullOrWhiteSpace(best.MainDeathWarning))
                sb.Append("避坑:").Append(best.MainDeathWarning).Append('。');

            // 精选最多 3 条最关键的时间轴流程步骤供 AI 借鉴行动顺序
            if (best.TimelineSteps.Count > 0)
            {
                sb.Append("流程:");
                int added = 0;
                for (int i = 0; i < best.TimelineSteps.Count && added < 3; i++)
                {
                    var st = best.TimelineSteps[i];
                    if (added > 0) sb.Append("→");
                    string shortSum = st.Summary.Length > 26 ? st.Summary[..26] : st.Summary;
                    sb.Append($"{st.FormatTimeLabel()}{shortSum}");
                    added++;
                }
            }

            studyBrief = sb.ToString();
            SaveToDisk();
            return true;
        }
    }

    private DisasterCaseRecord? FindBestMatchingCaseLocked(string disasterName)
    {
        if (_cases.Count == 0) return null;

        // 1. 优先精确匹配同一种灾难类型中存活率最高的案例
        var exact = _cases
            .Where(c => string.Equals(c.DisasterType, disasterName, StringComparison.Ordinal))
            .OrderByDescending(c => c.SurvivalRatePercent)
            .FirstOrDefault();
        if (exact != null) return exact;

        // 2. 次优匹配名称包含关键词（如复合灾难「火灾 + 瘟疫」匹配单火灾案例）
        var partial = _cases
            .Where(c => !string.IsNullOrWhiteSpace(disasterName) &&
                        (disasterName.Contains(c.DisasterType, StringComparison.Ordinal) ||
                         c.DisasterType.Contains(disasterName, StringComparison.Ordinal)))
            .OrderByDescending(c => c.SurvivalRatePercent)
            .FirstOrDefault();
        if (partial != null) return partial;

        // 3. 否则返回全馆存活率最高的通用跨灾典范
        return _cases.OrderByDescending(c => c.SurvivalRatePercent).FirstOrDefault();
    }

    private static DisasterCaseRecord BuildCaseRecord(
        SurvivalReport report,
        string disasterKey,
        IReadOnlyList<ArchiveTimelineStep> rawSteps)
    {
        string verdictLabel = report.Survivors > 0
            ? (report.SurvivalRatePercent >= HighSurvivalThresholdPercent ? "高存活典范" : "幸存参考")
            : "覆灭警示录";
        string title = $"{disasterKey}·{report.SurvivalRatePercent:F0}%{verdictLabel}(#{report.Seed})";

        // 提取单打独斗 vs 派系抱团存活率对比
        string stratComp = string.Empty;
        if (report.TraitGroupSurvival.TryGetValue("单打独斗(独立求生者)", out var solo) &&
            report.TraitGroupSurvival.TryGetValue("派系抱团(KOL与追随者)", out var faction))
        {
            float soloPct = solo.Total > 0 ? solo.Survivors * 100f / solo.Total : 0f;
            float facPct = faction.Total > 0 ? faction.Survivors * 100f / faction.Total : 0f;
            stratComp = faction.Total > 0
                ? $"抱团存活{facPct:F0}%({faction.Survivors}/{faction.Total}) vs 单干{soloPct:F0}%({solo.Survivors}/{solo.Total})"
                : $"全员独立求生存活{soloPct:F0}%({solo.Survivors}/{solo.Total})";
        }

        // 提取最高胜出势力摘要
        string winFaction = "无主导派系(自由求生为主)";
        if (report.TopFactions.Count > 0)
        {
            var top = report.TopFactions[0];
            string aliveStr = top.IsAlive ? "领袖生还" : "领袖阵亡";
            winFaction = $"{top.Name}({top.Occupation})【{top.DoctrineTitle}】({aliveStr}·存徒{top.SurvivingFollowers}人·余粮{top.RemainingSupplies:F0})";
        }

        // 提取头号死因警示
        DeathCause worstCause = DeathCause.None;
        int worstDeaths = 0;
        foreach (var kv in report.DeathsByCause)
        {
            if (kv.Key != DeathCause.None && kv.Value > worstDeaths)
            {
                worstCause = kv.Key;
                worstDeaths = kv.Value;
            }
        }
        string deathWarn = worstDeaths > 0
            ? $"头号死因为{SurvivalReport.GetDeathCauseLabel(worstCause)}({worstDeaths}人)"
            : "全员奇迹零伤亡";
        if (report.DeathsByCause.TryGetValue(DeathCause.Starvation, out int starved) && starved > 0 && worstCause != DeathCause.Starvation)
            deathWarn += $"，另{starved}人断粮饿死";
        if (report.PeakRoadDeadlockPercent >= 12f)
            deathWarn += $"，道路死锁峰值{report.PeakRoadDeadlockPercent:F0}%";

        // 提取代表性自制武器/工具（按实战生效次数降序）
        var tools = report.NotableInventions
            .OrderByDescending(t => t.UsesCount)
            .Take(4)
            .Select(t => $"{t.Name}({t.GetPrimaryEffectTag()},效{t.UsesCount}次)")
            .ToList();

        // 自动凝练 3~4 条结构化经验教训
        var lessons = new List<string>(4);
        if (report.SafeZoneSurvivors > 0)
            lessons.Add($"提前规划路线抵达北山安全区可显著保命（本局安全区生还 {report.SafeZoneSurvivors} 人）。");
        if (!string.IsNullOrWhiteSpace(stratComp))
            lessons.Add($"路线实测对比：{stratComp}。");
        if (tools.Count > 0)
            lessons.Add($"自造抗灾装备实测有效：{string.Join("；", tools)}。");
        if (worstDeaths > 0)
            lessons.Add($"核心风险警示：{deathWarn}，需提前备粮、避堵或打造针对性装备。");

        // 精选最多 12 条最具代表性的时间轴流程节点
        var compactSteps = SelectRepresentativeSteps(rawSteps, maxSteps: 12);

        return new DisasterCaseRecord
        {
            CaseId = $"{DateTime.UtcNow:yyyyMMddHHmmss}_{report.Seed}",
            Title = title,
            ArchivedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
            Seed = report.Seed,
            DisasterType = disasterKey,
            TotalPopulation = report.TotalPopulation,
            Survivors = report.Survivors,
            SurvivalRatePercent = MathF.Round(report.SurvivalRatePercent, 1),
            SafeZoneSurvivors = report.SafeZoneSurvivors,
            StrategyComparison = stratComp,
            WinningFactionSummary = winFaction,
            MainDeathWarning = deathWarn,
            EffectiveTools = tools,
            KeyLessons = lessons,
            TimelineSteps = compactSteps,
            TimesStudiedByAi = 0
        };
    }

    private static List<ArchiveTimelineStep> SelectRepresentativeSteps(IReadOnlyList<ArchiveTimelineStep> rawSteps, int maxSteps)
    {
        if (rawSteps == null || rawSteps.Count == 0) return new List<ArchiveTimelineStep>();
        if (rawSteps.Count <= maxSteps)
            return rawSteps.Select(s => new ArchiveTimelineStep
            {
                SimHour = MathF.Round(s.SimHour, 1),
                RemainingCountdownHours = MathF.Round(s.RemainingCountdownHours, 1),
                Category = s.Category,
                Summary = s.Summary
            }).ToList();

        // 均匀抽样保留首尾与关键转折，覆盖全周期流程
        var selected = new List<ArchiveTimelineStep>(maxSteps);
        for (int i = 0; i < maxSteps; i++)
        {
            int idx = (int)MathF.Round(i * (rawSteps.Count - 1) / (float)(maxSteps - 1));
            var s = rawSteps[idx];
            selected.Add(new ArchiveTimelineStep
            {
                SimHour = MathF.Round(s.SimHour, 1),
                RemainingCountdownHours = MathF.Round(s.RemainingCountdownHours, 1),
                Category = s.Category,
                Summary = s.Summary
            });
        }
        return selected;
    }
}
