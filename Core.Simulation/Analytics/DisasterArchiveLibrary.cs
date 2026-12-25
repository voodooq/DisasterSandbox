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
/// 注入 AI 大脑的极简目录索引项（O(1) 恒定上下文体积，绝不随轮次增长膨胀）
/// </summary>
public sealed record ArchiveIndexEntry(
    string Code,
    string Disaster,
    int SurvivalPercent,
    string Tags);

/// <summary>
/// 存入「城市抗灾资料馆」的单卷历代高存活典范流程档案（供后续轮次 AI 自主按索引借阅学习）
/// </summary>
public sealed class DisasterCaseRecord
{
    public string IndexCode { get; set; } = string.Empty;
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
    public List<string> IndexTags { get; set; } = new();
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
/// - 采用两级索引（Agentic RAG）设计：馆内可长期积累最多 36 卷历代高存活案例（每类灾难保留 Top 5）；
/// - 每次只向 AI 暴露最多 6 条极简目录索引（O(1) 恒定上下文 ≤ 120 tokens），由 AI 自主挑选卷号借阅学习；
/// - 借阅正文仅在当次思考一次性消化成「个人学习心得」后立即卸下，彻底杜绝多轮日志撑爆 8K 上下文。
/// </summary>
public sealed class DisasterArchiveLibrary
{
    public const int MaxCasesPerDisaster = 5;
    public const int MaxTotalCases = 36;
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
                        lib.EnsureIndexMetadataLocked();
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
            record.IndexCode = AllocateNextIndexCodeLocked();
            _cases.Add(record);

            // 按灾难类型裁剪只留 Top 5 最高存活案例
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

            EnsureIndexMetadataLocked();
            SaveToDisk();
            return new ArchiveSaveOutcome(true, reason, record);
        }
    }

    /// <summary>
    /// 生成注入全城 AI 上下文的极简资料馆目录提示（兼容旧批处理通道，控制在 ~55 字内）
    /// </summary>
    public string? GetCatalogHintForDisaster(string disasterName)
    {
        lock (_sync)
        {
            if (_cases.Count == 0) return null;
            EnsureIndexMetadataLocked();
            var best = FindBestMatchingCaseLocked(disasterName);
            if (best == null) return null;
            string matchTag = string.Equals(best.DisasterType, disasterName, StringComparison.Ordinal) ? "同类典范" : "跨灾参考";
            return $"城中抗灾资料馆存有{_cases.Count}卷历代记录({matchTag}[{best.IndexCode}]《{best.Title}》存活{best.SurvivalRatePercent:F0}%)，可设targetIntent=library前往研读";
        }
    }

    /// <summary>
    /// 【两级索引第一级】生成恒定 O(1) 大小的轻量目录索引（硬上限 maxEntries<=6 条），
    /// 无论资料馆积累了 10 卷还是 36 卷历史日志，发给 AI 的目录永远紧凑 ≤ 120 tokens，由 AI 自己挑选 studyCaseId 学习！
    /// </summary>
    public IReadOnlyList<ArchiveIndexEntry> BuildCompactIndexForAi(string disasterName, int maxEntries = 6)
    {
        int limit = Math.Clamp(maxEntries, 1, 6);
        lock (_sync)
        {
            if (_cases.Count == 0) return Array.Empty<ArchiveIndexEntry>();
            EnsureIndexMetadataLocked();

            var picked = new List<DisasterCaseRecord>(limit);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryTake(IEnumerable<DisasterCaseRecord> source, int takeCap)
            {
                int added = 0;
                foreach (var c in source)
                {
                    if (picked.Count >= limit || added >= takeCap) break;
                    if (seen.Add(c.IndexCode))
                    {
                        picked.Add(c);
                        added++;
                    }
                }
            }

            // 1. 优先挑选当前同类灾难的最高存活卷宗（最多 3 卷，保留多样性给其他灾难跨界启发）
            TryTake(
                _cases.Where(c => string.Equals(c.DisasterType, disasterName, StringComparison.Ordinal))
                      .OrderByDescending(c => c.SurvivalRatePercent),
                takeCap: 3);

            // 2. 次优挑选包含关键词的关联灾难卷宗（最多 2 卷）
            if (picked.Count < limit && !string.IsNullOrWhiteSpace(disasterName))
            {
                TryTake(
                    _cases.Where(c => disasterName.Contains(c.DisasterType, StringComparison.Ordinal) ||
                                      c.DisasterType.Contains(disasterName, StringComparison.Ordinal))
                          .OrderByDescending(c => c.SurvivalRatePercent),
                    takeCap: 2);
            }

            // 3. 补齐不同灾难类型的全馆高存活典范（让不同职业 AI 能够跨灾横向借鉴）
            if (picked.Count < limit)
            {
                var distinctDisasterBest = _cases
                    .GroupBy(c => c.DisasterType, StringComparer.Ordinal)
                    .Select(g => g.OrderByDescending(x => x.SurvivalRatePercent).First())
                    .OrderByDescending(x => x.SurvivalRatePercent);
                TryTake(distinctDisasterBest, takeCap: limit);
            }

            // 4. 若仍有空位，按全馆存活率补满
            if (picked.Count < limit)
            {
                TryTake(_cases.OrderByDescending(c => c.SurvivalRatePercent), takeCap: limit);
            }

            var entries = new List<ArchiveIndexEntry>(picked.Count);
            for (int i = 0; i < picked.Count; i++)
            {
                var c = picked[i];
                string shortDisaster = c.DisasterType.Length > 10 ? c.DisasterType[..10] : c.DisasterType;
                string tags = c.IndexTags.Count > 0 ? string.Join("/", c.IndexTags.Take(3)) : "生存经验";
                if (tags.Length > 26) tags = tags[..26];
                entries.Add(new ArchiveIndexEntry(
                    c.IndexCode,
                    shortDisaster,
                    (int)MathF.Round(c.SurvivalRatePercent),
                    tags));
            }
            return entries;
        }
    }

    /// <summary>
    /// 【两级索引第二级】按 AI 自主挑选的短索引号（如 C2）精准借阅对应卷宗；未指定或找不到时自动回退最佳匹配卷宗
    /// </summary>
    public bool TryBorrowCaseByCode(
        string? caseCode,
        string disasterName,
        out string indexCode,
        out string caseTitle,
        out string studyBrief)
    {
        indexCode = string.Empty;
        caseTitle = string.Empty;
        studyBrief = string.Empty;

        lock (_sync)
        {
            if (_cases.Count == 0) return false;
            EnsureIndexMetadataLocked();

            DisasterCaseRecord? chosen = null;
            if (!string.IsNullOrWhiteSpace(caseCode))
            {
                string norm = caseCode.Trim();
                chosen = _cases.FirstOrDefault(c => string.Equals(c.IndexCode, norm, StringComparison.OrdinalIgnoreCase));
            }

            chosen ??= FindBestMatchingCaseLocked(disasterName);
            if (chosen == null) return false;

            chosen.TimesStudiedByAi++;
            indexCode = chosen.IndexCode;
            caseTitle = chosen.Title;
            studyBrief = FormatCompactStudyBrief(chosen);
            SaveToDisk();
            return true;
        }
    }

    /// <summary>
    /// 当 AI 走到城市抗灾资料馆时调用（默认匹配最佳典范卷宗，兼容原有接口）
    /// </summary>
    public bool TryBorrowStudyBrief(string disasterName, out string caseTitle, out string studyBrief) =>
        TryBorrowCaseByCode(null, disasterName, out _, out caseTitle, out studyBrief);

    private static string FormatCompactStudyBrief(DisasterCaseRecord chosen)
    {
        var sb = new StringBuilder(200);
        sb.Append($"《{chosen.Title}》({chosen.DisasterType},存活{chosen.Survivors}/{chosen.TotalPopulation}={chosen.SurvivalRatePercent:F0}%,安全区{chosen.SafeZoneSurvivors}人)。");
        if (!string.IsNullOrWhiteSpace(chosen.StrategyComparison))
            sb.Append(chosen.StrategyComparison).Append('。');
        if (chosen.EffectiveTools.Count > 0)
            sb.Append("管用工具:").Append(string.Join("、", chosen.EffectiveTools.Take(2))).Append('。');
        if (!string.IsNullOrWhiteSpace(chosen.MainDeathWarning))
            sb.Append("避坑:").Append(chosen.MainDeathWarning).Append('。');

        // 精选最多 3 条最关键的时间轴流程步骤供 AI 一次性消化（消化成心得后原文立刻卸下）
        if (chosen.TimelineSteps.Count > 0)
        {
            sb.Append("流程:");
            int added = 0;
            for (int i = 0; i < chosen.TimelineSteps.Count && added < 3; i++)
            {
                var st = chosen.TimelineSteps[i];
                if (added > 0) sb.Append("→");
                string shortSum = st.Summary.Length > 24 ? st.Summary[..24] : st.Summary;
                sb.Append($"{st.FormatTimeLabel()}{shortSum}");
                added++;
            }
        }
        return sb.ToString();
    }

    private string AllocateNextIndexCodeLocked()
    {
        int maxNum = 0;
        for (int i = 0; i < _cases.Count; i++)
        {
            string code = _cases[i].IndexCode;
            if (code.Length >= 2 && (code[0] == 'C' || code[0] == 'c') && int.TryParse(code[1..], out int num))
                maxNum = Math.Max(maxNum, num);
        }
        return $"C{maxNum + 1}";
    }

    private void EnsureIndexMetadataLocked()
    {
        var usedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _cases.Count; i++)
        {
            var c = _cases[i];
            if (string.IsNullOrWhiteSpace(c.IndexCode) || !usedCodes.Add(c.IndexCode))
            {
                c.IndexCode = AllocateNextIndexCodeLocked();
                usedCodes.Add(c.IndexCode);
            }
            if (c.IndexTags == null || c.IndexTags.Count == 0)
                c.IndexTags = BuildIndexTagsFromRecord(c);
        }
    }

    private static List<string> BuildIndexTagsFromRecord(DisasterCaseRecord c)
    {
        var tags = new List<string>(4);
        if (c.Title.Contains("化解", StringComparison.Ordinal) || c.TimelineSteps.Any(s => s.Category == "化解成功"))
            tags.Add("灾前化解");
        if (!string.IsNullOrWhiteSpace(c.StrategyComparison))
        {
            if (c.StrategyComparison.Contains("抱团", StringComparison.Ordinal) && c.StrategyComparison.Contains("单干", StringComparison.Ordinal))
                tags.Add(c.StrategyComparison.Length > 14 ? c.StrategyComparison[..14] : c.StrategyComparison);
        }
        if (c.EffectiveTools.Count > 0)
        {
            string firstTool = c.EffectiveTools[0];
            int paren = firstTool.IndexOf('(');
            string toolName = paren > 0 ? firstTool[..paren] : firstTool;
            if (toolName.Length > 8) toolName = toolName[..8];
            if (!string.IsNullOrWhiteSpace(toolName)) tags.Add(toolName);
        }
        if (c.SafeZoneSurvivors > 0 && tags.Count < 3)
            tags.Add($"安全区{c.SafeZoneSurvivors}人");
        if (!string.IsNullOrWhiteSpace(c.MainDeathWarning) && tags.Count < 3)
        {
            string warn = c.MainDeathWarning.Replace("头号死因为", "防", StringComparison.Ordinal);
            int p = warn.IndexOf('(');
            if (p > 0) warn = warn[..p];
            if (warn.Length > 8) warn = warn[..8];
            if (!string.IsNullOrWhiteSpace(warn)) tags.Add(warn);
        }
        if (tags.Count == 0)
            tags.Add(c.Survivors > 0 ? "幸存复盘" : "覆灭警示");
        return tags;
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

        // 提取头号死因警示（优先展示动态原创灾难的具体死因文案）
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
        string worstLabel = SurvivalReport.GetDeathCauseLabel(worstCause);
        if (worstCause == DeathCause.DynamicAnomaly && report.DynamicDeathsByLabel.Count > 0)
        {
            var topDyn = report.DynamicDeathsByLabel.OrderByDescending(kv => kv.Value).First();
            worstLabel = topDyn.Key;
        }
        string deathWarn = worstDeaths > 0
            ? $"头号死因为{worstLabel}({worstDeaths}人)"
            : "全员奇迹零伤亡";
        if (report.DeathsByCause.TryGetValue(DeathCause.Starvation, out int starved) && starved > 0 && worstCause != DeathCause.Starvation)
            deathWarn += $"，另{starved}人断粮饿死";
        if (report.PeakRoadDeadlockPercent >= 12f)
            deathWarn += $"，道路死锁峰值{report.PeakRoadDeadlockPercent:F0}%";

        // 提取代表性自制武器/工具：严格仅收录真实在模拟中发挥过物理作用的装备（UsesCount > 0），杜绝把“效0次”标为实测有效
        var tools = report.NotableInventions
            .Where(t => t.UsesCount > 0)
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

        var record = new DisasterCaseRecord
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
        record.IndexTags = BuildIndexTagsFromRecord(record);
        return record;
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
