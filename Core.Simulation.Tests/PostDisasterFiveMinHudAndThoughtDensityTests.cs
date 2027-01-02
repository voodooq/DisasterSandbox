using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Analytics;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// v1.6.6-p1 灾后 5 分钟挂钟目标节奏、顶栏灾后倒计时进度与灾前思考配额密度恢复回归单测。
/// </summary>
public sealed class PostDisasterFiveMinHudAndThoughtDensityTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void ResolvePostDisasterTargetMinutes_DefaultsAndClamping()
    {
        Assert.Equal(5.0f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: true, rawOverride: null));
        Assert.Equal(0.0f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: false, rawOverride: null));
        Assert.Equal(5.0f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: true, rawOverride: "  "));
        Assert.Equal(5.0f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: true, rawOverride: "0"));
        Assert.Equal(5.0f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: true, rawOverride: "-3"));
        Assert.Equal(0.0f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: false, rawOverride: "bad"));

        Assert.Equal(2.0f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: true, rawOverride: "0.5"));
        Assert.Equal(15.0f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: true, rawOverride: "40"));
        Assert.Equal(6.5f, WorldScaleConfig.ResolvePostDisasterTargetMinutes(isLiveMode: true, rawOverride: "6.5"), precision: 3);
    }

    [Theory]
    [InlineData(DisasterIntensityPreset.StandardEvolution, 12f)]
    [InlineData(DisasterIntensityPreset.HighRiskApocalypse, 16f)]
    [InlineData(DisasterIntensityPreset.AbyssTier4, 20f)]
    public void PostDisasterWallClock_FinishesWithinTargetFiveMinutes_UnderLowCpuFps(
        DisasterIntensityPreset preset,
        float postHours)
    {
        var cfg = new WorldScaleConfig
        {
            Preset = WorldPreset.SmallTown,
            Seed = 9601,
            MapSizeMeters = 580f,
            PopulationCount = 12,
            VehicleCount = 4,
            CountdownHours = 0f,
            PostDisasterHours = postHours,
            PureAiMode = true,
            IntensityPreset = preset,
            LiveBroadcastMode = true,
            PostDisasterTargetMinutes = 5.0f
        };
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        float ratePerSec = engine.ComputeTargetPostDisasterHoursPerSec();
        Assert.Equal(postHours / 300f, ratePerSec, precision: 5);

        // 模拟云端 4 FPS 纯 CPU 场景：每帧真实经过 wallDt=0.25s，渲染 dt 仅推进 0.05s
        // 先确保市民置为无伤避免测试途中被火灾团灭掩盖超时收口路径
        foreach (var a in engine.Agents)
        {
            a.X = engine.Layout.SafeZoneZ * 0f;
            a.Z = engine.Layout.SafeZoneZ - 120f;
            a.Health = 1.0f;
            a.SuppliesDays = 10.0f;
        }
        int frames = 0;
        while (!engine.IsCompleted && frames < 1300)
        {
            engine.Step(0.05f, simHoursPerSec: ratePerSec);
            if (!engine.IsCompleted)
                engine.AdvancePostDisasterWallClock((0.25f - 0.05f) * ratePerSec);
            frames++;
        }

        // 300s / 0.25s = 1200 帧（允许极小浮点误差 1198..1202）
        Assert.True(engine.IsCompleted);
        Assert.InRange(frames, 1198, 1202);
        Assert.Equal(SimulationEndState.SurvivorsVictory, engine.EndState);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(15)]
    [InlineData(60)]
    [InlineData(120)]
    public void PostDisasterDebtAccumulator_ZeroDoubleCounting_Across4To120Fps(int fps)
    {
        var cfg = new WorldScaleConfig
        {
            Preset = WorldPreset.SmallTown,
            Seed = 9610 + fps,
            MapSizeMeters = 580f,
            PopulationCount = 12,
            VehicleCount = 4,
            CountdownHours = 0f,
            PostDisasterHours = 16f,
            PureAiMode = true,
            IntensityPreset = DisasterIntensityPreset.HighRiskApocalypse,
            LiveBroadcastMode = true,
            PostDisasterTargetMinutes = 5.0f
        };
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        foreach (var a in engine.Agents)
        {
            a.X = 0f;
            a.Z = engine.Layout.SafeZoneZ - 120f;
            a.Health = 1.0f;
            a.SuppliesDays = 10.0f;
        }

        const float fixedStep = 1f / 20f;
        float ratePerSec = engine.ComputeTargetPostDisasterHoursPerSec();
        float wallDt = 1f / fps;
        float clampedDt = MathF.Min(wallDt, 0.05f);
        float simAccum = 0f;
        float debtSec = 0f;
        float totalRealSec = 0f;
        int flushCount = 0;

        int maxFrames = fps * 360;
        for (int f = 0; f < maxFrames && !engine.IsCompleted; f++)
        {
            totalRealSec += wallDt;
            simAccum += clampedDt;
            float steppedPostSimSec = 0f;
            int maxSub = 24;
            while (simAccum >= fixedStep && maxSub-- > 0 && !engine.IsCompleted)
            {
                engine.Step(fixedStep, simHoursPerSec: ratePerSec);
                steppedPostSimSec += fixedStep;
                simAccum -= fixedStep;
            }
            if (!engine.IsCompleted)
            {
                float flushedHours = engine.AdvancePostDisasterByDebt(ref debtSec, wallDt, steppedPostSimSec);
                if (flushedHours > 0f) flushCount++;
            }
        }

        Assert.True(engine.IsCompleted);
        Assert.Equal(SimulationEndState.SurvivorsVictory, engine.EndState);
        // 全帧率档位均必须落在 300s ± 5%（285s..315s）
        Assert.InRange(totalRealSec, 285f, 315f);
        if (fps >= 60)
            Assert.Equal(0, flushCount);
        else
            Assert.True(flushCount > 0);
    }

    [Fact]
    public void AdvancePostDisasterWallClock_NoOpDuringPreDisaster()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9602);
        cfg.LiveBroadcastMode = true;
        cfg.PostDisasterTargetMinutes = 5.0f;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        float before = engine.RemainingCountdownHours;
        float moved = engine.AdvancePostDisasterWallClock(2.5f);
        Assert.Equal(0f, moved);
        Assert.Equal(before, engine.RemainingCountdownHours);
    }

    [Fact]
    public void TopHudTimeStatus_FormatsPostDisasterRemainingAndPercent()
    {
        // 旧单参重载维持兼容
        Assert.Equal("灾变进行中", BroadcastStatusSnapshot.FormatTimeStatus(0f));
        Assert.Equal("灾变进行中", BroadcastStatusSnapshot.FormatTimeStatus(-4f));

        // 直播目标分钟数模式：显示 MM:SS 倒计时
        Assert.Equal("T-12:30", BroadcastStatusSnapshot.FormatTimeStatus(12.5f, 16f, 5f));
        Assert.Equal("灾变进行中 · 剩 05:00", BroadcastStatusSnapshot.FormatTimeStatus(0f, 16f, 5f));
        Assert.Equal("灾变进行中 · 剩 02:30", BroadcastStatusSnapshot.FormatTimeStatus(-8f, 16f, 5f));
        Assert.Equal("灾变进行中 · 剩 00:00", BroadcastStatusSnapshot.FormatTimeStatus(-16f, 16f, 5f));

        // 非直播无目标分钟数模式：显示进度百分比
        Assert.Equal("灾变进行中 0%", BroadcastStatusSnapshot.FormatTimeStatus(0f, 16f, 0f));
        Assert.Equal("灾变进行中 25%", BroadcastStatusSnapshot.FormatTimeStatus(-4f, 16f, 0f));
        Assert.Equal("灾变进行中 100%", BroadcastStatusSnapshot.FormatTimeStatus(-18f, 16f, 0f));

        var livePostCfg = new WorldScaleConfig
        {
            Preset = WorldPreset.SmallTown,
            Seed = 9603,
            MapSizeMeters = 580f,
            PopulationCount = 12,
            VehicleCount = 4,
            CountdownHours = 0f,
            PostDisasterHours = 16f,
            PureAiMode = true,
            LiveBroadcastMode = true,
            PostDisasterTargetMinutes = 5.0f
        };
        var livePost = new SimulationEngine(livePostCfg, new FireDisasterModule());
        var snap = livePost.GetBroadcastStatusSnapshot("怪兽入侵");
        Assert.Equal("灾变进行中 · 剩 05:00", snap.TimeStatusText);
        Assert.Equal(BroadcastMoodStage.Climax, snap.MoodStage);
    }

    [Fact]
    public void LivePreDisasterThoughtDensity_ScalesIntervalWithoutTruncatingBudget()
    {
        var liveCfg = WorldScaleConfig.CreatePureAiTown(24, seed: 9604);
        liveCfg.LiveBroadcastMode = true;
        liveCfg.PreDisasterTimeScale = 2.5f;
        var live = new SimulationEngine(liveCfg, new FireDisasterModule()) { UseThoughtQuotaClock = true };

        var nonLiveCfg = WorldScaleConfig.CreatePureAiTown(24, seed: 9604);
        var nonLive = new SimulationEngine(nonLiveCfg, new FireDisasterModule()) { UseThoughtQuotaClock = true };

        var gov = new LLMCostGovernor { DailyBudgetUsd = 10.0 };

        // 预算正常时：直播灾前按 2.5x 解耦压缩发车间隔，不被深夜低观众 2.4x 拉死
        double liveInterval = LLMScheduler.ComputeEffectiveLiveDispatchIntervalSec(live, gov, 5.0, activeViewers: 1, isOffPeakHour: true);
        double nonLiveInterval = LLMScheduler.ComputeEffectiveLiveDispatchIntervalSec(nonLive, gov, 5.0, activeViewers: 1, isOffPeakHour: true);
        Assert.Equal(2.0, liveInterval, precision: 3);
        Assert.True(nonLiveInterval > 10.0, $"Expected non-live off-peak throttle > 10s, got {nonLiveInterval}");

        // 预算触发 L1（>=70%）时仍正常放大间隔保护成本上限
        gov.RecordLlmUsage(inputTokens: 18_000_000, outputTokens: 0);
        Assert.Equal(CostDegradeLevel.L1_ThrottleNonCritical, gov.CurrentLevel);
        double throttledLive = LLMScheduler.ComputeEffectiveLiveDispatchIntervalSec(live, gov, 5.0, activeViewers: 10, isOffPeakHour: false);
        Assert.True(throttledLive > liveInterval);

        // 满额配额推进：usedBudgetRatio 精确达到 1.0（彻底消除 0.40 截断）
        while (live.RemainingCountdownHours > 0f)
            live.AdvancePreDisasterThoughtClock();
        float usedRatio = live.PreDisasterThoughtsCompleted / (float)live.PreDisasterThoughtBudget;
        Assert.Equal(1.0f, usedRatio, precision: 3);

        // 硬红线核验
        byte[] promptBytes = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        Assert.Equal(LockedStaticPromptSha256, Convert.ToHexString(SHA256.HashData(promptBytes)));
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
