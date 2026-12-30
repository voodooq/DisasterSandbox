using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// RunTelemetryLogger 自动测试日志落盘器单元测试：
/// 覆盖 UTF-8 BOM 表头与多局追加、RFC 4180 CSV 转义、防重复与防空行中止、
/// 全部 7 类关键里程碑 JSONL 格式校验、Excel 锁文件自动降级 fallback、
/// 以及 StaticSingleStreamingSystemPrompt 字节级零改动校验。
/// </summary>
public sealed class RunTelemetryLoggerTests : IDisposable
{
    private readonly string _tempDir;

    public RunTelemetryLoggerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ds_telemetry_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 忽略临时目录清理异常
        }
    }

    private static SimulationEngine CreateTestEngine(int seed = 42, int pop = 24)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(pop, seed, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        engine.UseThoughtQuotaClock = true;
        return engine;
    }

    [Fact]
    public void SummaryCsv_WritesUtf8BomHeader_AppendsMultipleRunsWithoutDuplicateHeader_AndEscapesSpecialChars()
    {
        // 第 1 局：故意包含逗号、双引号与换行的灾难名和模型名，验证标准 RFC 4180 转义
        var e1 = CreateTestEngine(seed: 101, pop: 24);
        var log1 = new RunTelemetryLogger(_tempDir, "model/qwen4:35b", "Local", new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(8)), "run_001");
        e1.TelemetryLogger = log1;
        log1.BeginRun(e1, "model/qwen4:35b", "Local", "烈火, \"风眼\"\n复合灾");
        log1.LogLlmDone(0.2f, 27.8f, new LlmCallTelemetry(0, "张伟", 1.2, 2.3, 3.5, false, false, true, false), 0.233f, 0.01f);
        log1.LogLlmDone(0.4f, 27.6f, new LlmCallTelemetry(1, "李娜", 2.0, 3.0, 5.0, false, false, true, false), 0.233f, 0.02f);
        Assert.True(log1.FinalizeRun(e1, manualAbort: false));
        // 防重复写入：同一局再次调用 FinalizeRun 必须返回 false 且不新增第二行
        Assert.False(log1.FinalizeRun(e1, manualAbort: false));

        // 第 2 局：手动中止且无任何思考 -> 不应写入 CSV 空行
        var e2 = CreateTestEngine(seed: 102, pop: 24);
        var log2 = new RunTelemetryLogger(_tempDir, "gemini-3.5-flash-lite", "Cloud", new DateTimeOffset(2026, 12, 28, 10, 10, 0, TimeSpan.FromHours(8)), "run_002");
        Assert.False(log2.FinalizeRun(e2, manualAbort: true));

        // 第 3 局：已有思考后手动中止 -> 应追加为第 2 条数据行，且不重复表头
        var e3 = CreateTestEngine(seed: 103, pop: 24);
        var log3 = new RunTelemetryLogger(_tempDir, "gemini-3.5-flash-lite", "Cloud", new DateTimeOffset(2026, 12, 28, 10, 20, 0, TimeSpan.FromHours(8)), "run_003");
        e3.TelemetryLogger = log3;
        log3.BeginRun(e3, "gemini-3.5-flash-lite", "Cloud", "极寒暴雪");
        e3.AdvancePreDisasterThoughtClock();
        log3.LogLlmDone(0.23f, 27.77f, new LlmCallTelemetry(0, "王芳", 0.7, 0.5, 1.2, false, false, true, false), 0.233f, 0.01f);
        Assert.True(log3.FinalizeRun(e3, manualAbort: true));

        // 1) 校验 UTF-8 BOM (EF BB BF)
        byte[] raw = File.ReadAllBytes(log1.SummaryCsvPath);
        Assert.True(raw.Length >= 3);
        Assert.Equal(0xEF, raw[0]);
        Assert.Equal(0xBB, raw[1]);
        Assert.Equal(0xBF, raw[2]);

        // 2) 用标准 RFC 4180 解析器检查表头 + 恰好 2 行数据 + 40 列对齐 + 特殊字符还原
        string csvText = Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
        var rows = ParseRfc4180Csv(csvText);
        Assert.Equal(3, rows.Count);
        Assert.Equal(RunTelemetryLogger.SummaryCsvHeaders, rows[0]);
        Assert.Equal(41, rows[1].Count);
        Assert.Equal(41, rows[2].Count);

        int titleCol = Array.IndexOf(RunTelemetryLogger.SummaryCsvHeaders, "DisasterTitle");
        int reasonCol = Array.IndexOf(RunTelemetryLogger.SummaryCsvHeaders, "EndReason");
        int avgTtftCol = Array.IndexOf(RunTelemetryLogger.SummaryCsvHeaders, "AvgTtftSec");
        int avgGenCol = Array.IndexOf(RunTelemetryLogger.SummaryCsvHeaders, "AvgGenSec");
        int emptyHourCol = Array.IndexOf(RunTelemetryLogger.SummaryCsvHeaders, "SupermarketEmptySimHour");

        Assert.Equal("烈火, \"风眼\"\n复合灾", rows[1][titleCol]);
        Assert.Equal("1.600", rows[1][avgTtftCol]);
        Assert.Equal("2.650", rows[1][avgGenCol]);
        Assert.Equal(string.Empty, rows[1][emptyHourCol]); // 未搬空必须留空

        Assert.Equal("run_003", rows[2][0]);
        Assert.Equal("ManualAbort", rows[2][reasonCol]);
    }

    [Fact]
    public void Jsonl_EmitsAllMilestoneEventsWithStandardEnvelopeAndValidJson()
    {
        var engine = CreateTestEngine(seed: 202, pop: 24);
        var logger = new RunTelemetryLogger(_tempDir, "AtomicChat/Qwen4-35B:Q4_K_M", "Local", new DateTimeOffset(2026, 12, 28, 11, 0, 0, TimeSpan.FromHours(8)), "run_jsonl");
        engine.TelemetryLogger = logger;

        logger.BeginRun(engine, "AtomicChat/Qwen4-35B:Q4_K_M", "Local", "测试双灾");
        logger.LogLlmDone(0.5f, 27.5f, new LlmCallTelemetry(0, "林华", 1.1, 2.2, 3.3, false, false, true, false), 0.233f, 0.05f);
        logger.LogLlmDone(0.7f, 27.3f, new LlmCallTelemetry(1, "周敏", 30.0, 0.0, 30.0, true, false, false, false), 0.0f, 0.05f);
        logger.LogLlmDone(0.9f, 27.1f, new LlmCallTelemetry(2, "赵强", 1.5, 0.8, 2.3, false, true, false, false), 0.0f, 0.05f);
        logger.LogCrisisEval(1.0f, 27.0f, 0, "医师林华", 1, 0, 22, 0f, true, false, false, "方向正确");
        logger.LogSupermarket(1.2f, 26.8f, 0, "医师林华", 1.2f, 0f, 67.2f);
        logger.LogSupermarketEmpty(1.2f, 26.8f);
        logger.LogHelipad(23.0f, 5.0f, "refuel", 3, "技工陈杰", 70f, false, EvacAircraftState.StandbyRefueling, 0, 0, "油量35%→70%");
        logger.LogSabotage(23.5f, 4.5f, 4, "保安刘明", "末日加速派", "SabotageHelipad", "停机坪", true, 1, "停机坪放油25%");
        logger.LogAccusation(24.0f, 4.0f, 0, "医师林华", 4, "保安刘明", 2, 2, true, "目击破坏停机坪");
        logger.LogExpulsion(24.2f, 3.8f, 4, "保安刘明", true, "末日加速派", 3, false, true, true, 1);
        logger.LogDisasterBurst(28.0f, 0.0f, "测试双灾", 0.55f, 30.3f, 0.697f);
        logger.LogAnomaly(28.5f, -0.5f, "bounds_clamp", "坐标越界已修正", "x=999");
        Assert.True(logger.FinalizeRun(engine, manualAbort: false));

        // 校验文件名安全清洗（无非法斜杠/冒号）
        string fileName = Path.GetFileName(logger.JsonlPath);
        Assert.StartsWith("run_20261228_110000_AtomicChat_Qwen4-35B_Q4_K_M", fileName);
        Assert.EndsWith(".jsonl", fileName);

        string[] lines = File.ReadAllLines(logger.JsonlPath, Encoding.UTF8);
        var seenEvents = new HashSet<string>();
        foreach (string line in lines)
        {
            Assert.False(string.IsNullOrWhiteSpace(line));
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            Assert.True(root.TryGetProperty("ts", out _));
            Assert.True(root.TryGetProperty("simHour", out _));
            Assert.True(root.TryGetProperty("countdownHour", out _));
            Assert.True(root.TryGetProperty("event", out var evProp));
            string evName = evProp.GetString()!;
            seenEvents.Add(evName);

            if (evName == "crisis_eval")
                Assert.Equal(0.0, root.GetProperty("dtCountdownHours").GetDouble(), 4);
            if (evName == "disaster_burst")
                Assert.Equal(0.697, root.GetProperty("hazardIntensityScale").GetDouble(), 3);
        }

        Assert.Contains("run_start", seenEvents);
        Assert.Contains("llm_done", seenEvents);
        Assert.Contains("crisis_eval", seenEvents);
        Assert.Contains("supermarket", seenEvents);
        Assert.Contains("supermarket_empty", seenEvents);
        Assert.Contains("helipad", seenEvents);
        Assert.Contains("sabotage", seenEvents);
        Assert.Contains("accusation", seenEvents);
        Assert.Contains("expulsion", seenEvents);
        Assert.Contains("disaster_burst", seenEvents);
        Assert.Contains("anomaly", seenEvents);
        Assert.Contains("run_end", seenEvents);

        // 确认熔断与畸形计数写入 CSV
        var rows = ParseRfc4180Csv(File.ReadAllText(logger.SummaryCsvPath, Encoding.UTF8).TrimStart('\uFEFF'));
        int cbCol = Array.IndexOf(RunTelemetryLogger.SummaryCsvHeaders, "CircuitBreakCount");
        int mjCol = Array.IndexOf(RunTelemetryLogger.SummaryCsvHeaders, "MalformedJsonCount");
        int emptyCol = Array.IndexOf(RunTelemetryLogger.SummaryCsvHeaders, "SupermarketEmptySimHour");
        Assert.Equal("1", rows[1][cbCol]);
        Assert.Equal("1", rows[1][mjCol]);
        Assert.Equal("1.20", rows[1][emptyCol]);
    }

    [Fact]
    public void SummaryCsv_WhenLockedByExcel_FallsBackGracefullyWithoutThrowing()
    {
        string csvPath = Path.Combine(_tempDir, RunTelemetryLogger.SummaryCsvFileName);
        File.WriteAllText(csvPath, "locked", Encoding.UTF8);

        var warnings = new List<string>();
        using (var excelLock = new FileStream(csvPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var engine = CreateTestEngine(seed: 303, pop: 24);
            var logger = new RunTelemetryLogger(_tempDir, "local-model", "Local", runIdOverride: "lock_test_01", warningSink: msg => warnings.Add(msg));
            logger.BeginRun(engine, "local-model", "Local", "封锁测试");
            logger.LogLlmDone(0.2f, 27.8f, new LlmCallTelemetry(0, "吴刚", 1.0, 1.0, 2.0, false, false, true, false), 0.2f, 0.01f);

            var ex = Record.Exception(() => logger.FinalizeRun(engine, manualAbort: true));
            Assert.Null(ex);
            Assert.NotNull(logger.LastFallbackCsvPath);
            Assert.EndsWith("runs_summary_fallback_lock_test_01.csv", logger.LastFallbackCsvPath!);
            Assert.True(File.Exists(logger.LastFallbackCsvPath!));
            Assert.NotEmpty(warnings);

            byte[] fbRaw = File.ReadAllBytes(logger.LastFallbackCsvPath!);
            Assert.Equal(0xEF, fbRaw[0]);
            Assert.Equal(0xBB, fbRaw[1]);
            Assert.Equal(0xBF, fbRaw[2]);
            var rows = ParseRfc4180Csv(Encoding.UTF8.GetString(fbRaw, 3, fbRaw.Length - 3));
            Assert.Equal(2, rows.Count);
            Assert.Equal(41, rows[1].Count);
            Assert.Equal("lock_test_01", rows[1][0]);
        }
    }

    [Fact]
    public void EngineIntegration_EmitsCrisisEvalZeroCountdownAndSupermarketAndHelipadEvents()
    {
        var engine = CreateTestEngine(seed: 404, pop: 24);
        var logger = new RunTelemetryLogger(_tempDir, "local-int", "Local", runIdOverride: "int_01");
        engine.TelemetryLogger = logger;
        logger.BeginRun(engine, "local-int", "Local", "集成测试火灾");

        var plan = new CrisisSolutionPlan
        {
            Title = "集成测试火灾",
            Steps =
            {
                new CrisisStep { StepIndex = 1, GoalTitle = "排查消防泵", ProgressPercent = 0 },
                new CrisisStep { StepIndex = 2, GoalTitle = "联合断电", ProgressPercent = 0 },
                new CrisisStep { StepIndex = 3, GoalTitle = "全城阻断", ProgressPercent = 0 }
            }
        };
        engine.InstallCrisisPlan(plan);
        var actor = engine.Agents[0];
        float beforeCd = engine.RemainingCountdownHours;
        engine.ApplyCrisisAttemptEvaluation(actor, "联合工程排查消防泵", new CrisisEvaluationResult(true, false, 20, "方向准确", null, 1));
        Assert.Equal(beforeCd, engine.RemainingCountdownHours);

        // 模拟市民抵达东区超市领粮
        actor.X = engine.Layout.SupermarketPoint.X;
        actor.Z = engine.Layout.SupermarketPoint.Z;
        actor.VehicleId = null;
        actor.ShelteredInId = null;
        actor.SuppliesDays = 1.0f;
        actor.CurrentAction = Core.Simulation.Agents.ActionType.HoardSupplies;
        actor.LastSupermarketRestockSimHour = -10f;
        engine.Step(0.05f, simHoursPerSec: 0.01f);

        // 模拟市民抵达停机坪整备（储油泵补油）
        var helper = engine.Agents[1];
        helper.VehicleId = null;
        helper.ShelteredInId = null;
        helper.X = engine.Helipad.X;
        helper.Z = engine.Helipad.Z;
        helper.AiTargetIntent = "helipad";
        engine.Step(0.05f, simHoursPerSec: 0.01f);

        // 推进 1 次认知配额思考，满足手动中止写入 CSV 的 >=1 次思考前提
        engine.AdvancePreDisasterThoughtClock();
        // 推进至灾爆瞬间触发 disaster_burst 事件
        engine.UseThoughtQuotaClock = false;
        while (engine.RemainingCountdownHours > 0f)
            engine.Step(0.5f, simHoursPerSec: 10.0f);
        engine.Step(0.05f, simHoursPerSec: 1.0f);

        Assert.True(logger.FinalizeRun(engine, manualAbort: true));

        var events = File.ReadAllLines(logger.JsonlPath, Encoding.UTF8)
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("event").GetString()!)
            .ToList();
        Assert.Contains("run_start", events);
        Assert.Contains("crisis_eval", events);
        Assert.Contains("supermarket", events);
        Assert.Contains("helipad", events);
        Assert.Contains("disaster_burst", events);
        Assert.Contains("run_end", events);
    }

    [Fact]
    public void StaticSingleStreamingSystemPrompt_RemainsByteIdenticalAndClean()
    {
        string prompt = DualTrackLLMClient.StaticSingleStreamingSystemPrompt;
        byte[] utf8 = Encoding.UTF8.GetBytes(prompt);
        string sha = Convert.ToHexString(SHA256.HashData(utf8));

        // 锁定不包含任何遥测/动态/私有动机字段，且字节长度与哈希稳定（二期暗流已一次性静态合入 accuseNpcId/sabotageAction）
        Assert.DoesNotContain("RunTelemetryLogger", prompt);
        Assert.DoesNotContain("runs_summary", prompt);
        Assert.DoesNotContain("telemetry", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secretAgenda", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sabotageAction", prompt);
        Assert.Contains("accuseNpcId", prompt);
        Assert.Equal("FD59E1AB42E1A8D0BBF7DD30E17988FD941FE74AE1417EE2A4E3FC33BE92761D", sha);
    }

    [Fact]
    public void SummaryCsv_Legacy34ColumnFile_UpgradesSeamlesslyTo40ColumnsWithoutDataLoss()
    {
        // 预先构造一个旧版 34 列 runs_summary.csv（带 UTF-8 BOM）
        string legacyHeaders = string.Join(",", RunTelemetryLogger.SummaryCsvHeaders.Take(34));
        string legacyRow = string.Join(",", Enumerable.Range(0, 34).Select(i => i == 0 ? "legacy_run_01" : $"v{i}"));
        string csvPath = Path.Combine(_tempDir, RunTelemetryLogger.SummaryCsvFileName);
        File.WriteAllText(csvPath, legacyHeaders + "\r\n" + legacyRow + "\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var engine = CreateTestEngine(seed: 505, pop: 24);
        var logger = new RunTelemetryLogger(_tempDir, "new-model", "Local", runIdOverride: "new_run_40col");
        engine.TelemetryLogger = logger;
        logger.BeginRun(engine, "new-model", "Local", "兼容升级灾");
        engine.AdvancePreDisasterThoughtClock();
        Assert.True(logger.FinalizeRun(engine, manualAbort: true));

        byte[] raw = File.ReadAllBytes(csvPath);
        Assert.Equal(0xEF, raw[0]);
        Assert.Equal(0xBB, raw[1]);
        Assert.Equal(0xBF, raw[2]);

        var rows = ParseRfc4180Csv(Encoding.UTF8.GetString(raw, 3, raw.Length - 3));
        Assert.Equal(3, rows.Count);
        Assert.Equal(41, rows[0].Count);
        Assert.Equal(41, rows[1].Count);
        Assert.Equal(41, rows[2].Count);
        Assert.Equal("legacy_run_01", rows[1][0]);
        Assert.Equal(string.Empty, rows[1][34]); // 旧行平滑补齐空列
        Assert.Equal("new_run_40col", rows[2][0]);
        Assert.Equal("Off", rows[2][34]);
    }

    private static List<List<string>> ParseRfc4180Csv(string text)
    {
        var rows = new List<List<string>>();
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
            else if (c == '\r')
            {
                // 跳过 CR，交由 LF 换行结算
            }
            else if (c == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                if (row.Count > 1 || row[0].Length > 0)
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
            rows.Add(row);
        }

        return rows;
    }
}
