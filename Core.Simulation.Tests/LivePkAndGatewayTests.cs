using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Live;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// P3 红蓝互动 PK、白名单口令、昵称脱敏、锁票截止线、12s 神迹对冲、冷却封顶、
/// P0 零扣时回应、live_gift 日志隔离与静态 Prompt SHA-256 锁回归测试。
/// </summary>
public sealed class LivePkAndGatewayTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void CommandWhitelist_AndNicknameSanitizer_BlockFreeTextAndSensitiveWords()
    {
        Assert.Equal(LiveCommandKind.CheerBlue, LivePkEngine.ParseCommand("#蓝").Kind);
        Assert.Equal(LiveCommandKind.CheerBlue, LivePkEngine.ParseCommand("1").Kind);
        Assert.Equal(LiveCommandKind.CheerRed, LivePkEngine.ParseCommand("#红").Kind);
        Assert.Equal(LiveCommandKind.CheerRed, LivePkEngine.ParseCommand("2").Kind);
        Assert.Equal(LiveCommandKind.InspectSuspect, LivePkEngine.ParseCommand("#查3").Kind);
        Assert.Equal(3, LivePkEngine.ParseCommand("#查3").SlotOrCamNumber);
        Assert.Equal(LiveCommandKind.InspectSuspect, LivePkEngine.ParseCommand("c6").Kind);
        Assert.Equal(LiveCommandKind.VoteCamera, LivePkEngine.ParseCommand("7").Kind);
        Assert.Equal(LiveCommandKind.VoteCamera, LivePkEngine.ParseCommand("9").Kind);

        // 严禁自由文本与敏感词 #猜 / 押注
        Assert.Equal(LiveCommandKind.Invalid, LivePkEngine.ParseCommand("#猜1").Kind);
        Assert.Equal(LiveCommandKind.Invalid, LivePkEngine.ParseCommand("快去修飞机吧").Kind);
        Assert.Equal(LiveCommandKind.Invalid, LivePkEngine.ParseCommand("押注#1").Kind);
        Assert.Equal(LiveCommandKind.Invalid, LivePkEngine.ParseCommand("#查7").Kind);

        // 昵称清洗脱敏与敏感词降级
        Assert.Equal("阿明**", LivePkEngine.SanitizeViewerNickname("阿明!!!", "u1"));
        string blocked = LivePkEngine.SanitizeViewerNickname("赌博刷单群", "u_bad");
        Assert.StartsWith("神秘观察者#", blocked);
        string empty = LivePkEngine.SanitizeViewerNickname("@@@ ", "u_empty");
        Assert.StartsWith("神秘观察者#", empty);
    }

    [Fact]
    public void MysteryVotes_EnforceRevoteLimit_LockOnExpulsionOrBurst_AndRankDetectives()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 9301, maxKols: 5, saboteurMode: SaboteurMode.FixedTwo);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var slots = BroadcastStateBuilder.BuildMysterySuspectSlots(engine);
        Assert.Equal(6, slots.Count);

        var pk = new LivePkEngine { EnableL1EnvironmentalEvents = true };
        var director = new AutoDirector();

        var sabSlot = slots.First(s => engine.Agents[s.NpcId].IsSaboteur);
        var wrongSlot = slots.First(s => !engine.Agents[s.NpcId].IsSaboteur);

        Assert.True(pk.SubmitFreeCommand(engine, director, slots, "v1", "早起侦探", $"#查{wrongSlot.SlotNumber}").Accepted);
        pk.Tick(engine, 1.0f);
        // 第 1 次改票允许
        Assert.True(pk.SubmitFreeCommand(engine, director, slots, "v1", "早起侦探", $"#查{sabSlot.SlotNumber}").Accepted);
        // 第 2 次改票拒绝
        Assert.False(pk.SubmitFreeCommand(engine, director, slots, "v1", "早起侦探", $"#查{wrongSlot.SlotNumber}").Accepted);

        pk.Tick(engine, 2.0f);
        Assert.True(pk.SubmitFreeCommand(engine, director, slots, "v2", "二号观察", $"#查{sabSlot.SlotNumber}").Accepted);

        // 首位内奸被驱逐瞬间自动锁票
        engine.Agents[sabSlot.NpcId].IsExposedOrExpelled = true;
        pk.CheckAndApplyMysteryLock(engine);
        Assert.True(pk.IsMysteryLocked);
        Assert.False(pk.SubmitFreeCommand(engine, director, slots, "v3", "马后炮", $"#查{sabSlot.SlotNumber}").Accepted);

        var top = pk.BuildTopDetectives(engine, slots);
        Assert.Equal(2, top.Count);
        Assert.Equal("早起侦探**", top[0].MaskedNickname);
        Assert.Equal("二号观察**", top[1].MaskedNickname);
    }

    [Fact]
    public void ClashCounterPlay_ThunderstormAndSkyEye_CooldownsAndTitleCap()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 9302, maxKols: 5, saboteurMode: SaboteurMode.FixedTwo);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var pk = new LivePkEngine { EnableL1EnvironmentalEvents = true };

        // 1) 红方雷暴锁定停机坪 -> 12s 内蓝方护盾即时拦截（机坪+5%油）
        float fuel0 = engine.Helipad.FuelPercent;
        var thunder = pk.SubmitGift(engine, "r1", "红方观众", LiveSide.Red, LiveGiftTier.High);
        Assert.True(thunder.Accepted);
        Assert.Equal(LiveClashKind.RedThunderstormLock, pk.ActiveClash);

        var intercept = pk.SubmitGift(engine, "b1", "蓝方守护", LiveSide.Blue, LiveGiftTier.Medium);
        Assert.True(intercept.Accepted);
        Assert.Equal("intercept_thunder", intercept.Code);
        Assert.Equal(LiveClashKind.None, pk.ActiveClash);
        Assert.True(engine.Helipad.FuelPercent >= fuel0 + 4.9f);

        // 2) 蓝方 10s 天眼 -> 红方迷雾强行掐断
        pk.Tick(engine, 185f);
        var eye = pk.SubmitGift(engine, "b2", "蓝方大佬", LiveSide.Blue, LiveGiftTier.High);
        Assert.True(eye.Accepted);
        Assert.True(pk.IsSkyEyeActive);
        var fog = pk.SubmitGift(engine, "r2", "暗流帮主", LiveSide.Red, LiveGiftTier.Medium);
        Assert.True(fog.Accepted);
        Assert.Equal("intercept_skyeye", fog.Code);
        Assert.False(pk.IsSkyEyeActive);

        // 3) 冷却与冠名上限 4 人
        var cdFail = pk.SubmitGift(engine, "b3", "测试", LiveSide.Blue, LiveGiftTier.High);
        Assert.False(cdFail.Accepted);
        Assert.Equal("cooldown", cdFail.Code);

        for (int i = 0; i < 4; i++)
        {
            var tRes = pk.SubmitGift(engine, $"s{i}", $"金主{i}", LiveSide.Blue, LiveGiftTier.Title);
            Assert.True(tRes.Accepted);
            pk.Tick(engine, 16f);
        }
        var overCap = pk.SubmitGift(engine, "s5", "第五人", LiveSide.Blue, LiveGiftTier.Title);
        Assert.False(overCap.Accepted);
        Assert.Equal("title_cap", overCap.Code);

        // 红蓝冠名独立计算：蓝方满 4 人后，红方仍可独立冠名
        var redTitle = pk.SubmitGift(engine, "rs1", "红方金主", LiveSide.Red, LiveGiftTier.Title);
        Assert.True(redTitle.Accepted);
        Assert.Equal(4, pk.BlueSponsoredCount);
        Assert.Equal(1, pk.RedSponsoredCount);
    }

    [Fact]
    public void LiveTelemetry_LogsLiveGiftAndCsvLiveMode_AndP0ZeroCost_AndPromptLocked()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ds_live_test_{Guid.NewGuid():N}");
        try
        {
            var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 9303, maxKols: 3);
            var engine = new SimulationEngine(cfg, new FireDisasterModule());
            var logger = new RunTelemetryLogger(tempDir, "mock-model", "Cloud");
            logger.BeginRun(engine);
            logger.LogLlmDone(0.5f, 27.5f, new LlmCallTelemetry(0, "测试员", 0.5, 0.8, 1.3, false, false, true, false), 0.2f, 0.01f);
            logger.LogLiveGift(1.2f, 26.8f, "Blue", "Small", "blue_small_aid", "测试**", 0, "精准空投");
            Assert.True(logger.LiveMode);
            logger.FinalizeRun(engine, manualAbort: true);

            string jsonl = File.ReadAllText(logger.JsonlPath, Encoding.UTF8);
            Assert.Contains("\"event\":\"live_gift\"", jsonl);

            string[] csvLines = File.ReadAllLines(logger.SummaryCsvPath, Encoding.UTF8);
            Assert.Contains("LiveMode", csvLines[0]);
            Assert.EndsWith(",true", csvLines[1]);

            var scheduler = new LLMScheduler();
            scheduler.ResetForNewSimulation(engine);
            Assert.True(scheduler.EnqueueLiveSponsorP0Response(0, "蓝方空投回应"));
            Assert.True(scheduler.Gate.PendingCount >= 1);

            string actualSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt)));
            Assert.Equal(LockedStaticPromptSha256, actualSha);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
