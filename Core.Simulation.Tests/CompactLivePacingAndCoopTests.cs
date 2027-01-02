using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// v1.6.5-p1 紧凑 20 分钟直播节奏、高协作物理提速、冗余囤粮抑制与动态 user JSON 瓶颈提示回归单测。
/// </summary>
public sealed class CompactLivePacingAndCoopTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void ResolvePreDisasterTimeScale_DefaultsAndClamping()
    {
        Assert.Equal(2.5f, WorldScaleConfig.ResolvePreDisasterTimeScale(isLiveMode: true, rawOverride: null));
        Assert.Equal(1.0f, WorldScaleConfig.ResolvePreDisasterTimeScale(isLiveMode: false, rawOverride: null));
        Assert.Equal(2.5f, WorldScaleConfig.ResolvePreDisasterTimeScale(isLiveMode: true, rawOverride: "  "));
        Assert.Equal(1.0f, WorldScaleConfig.ResolvePreDisasterTimeScale(isLiveMode: false, rawOverride: "invalid"));

        Assert.Equal(0.5f, WorldScaleConfig.ResolvePreDisasterTimeScale(isLiveMode: true, rawOverride: "0.1"));
        Assert.Equal(5.0f, WorldScaleConfig.ResolvePreDisasterTimeScale(isLiveMode: true, rawOverride: "9.9"));
        Assert.Equal(1.8f, WorldScaleConfig.ResolvePreDisasterTimeScale(isLiveMode: true, rawOverride: "1.8"), precision: 3);
    }

    [Fact]
    public void PreDisasterTimeScale_AcceleratesPreDisasterOnly_PostDisasterStays1x()
    {
        var nonLiveCfg = WorldScaleConfig.CreatePureAiTown(24, seed: 9101);
        var liveCfg = WorldScaleConfig.CreatePureAiTown(24, seed: 9101);
        liveCfg.LiveBroadcastMode = true;
        liveCfg.PreDisasterTimeScale = WorldScaleConfig.ResolvePreDisasterTimeScale(isLiveMode: true);

        var nonLive = new SimulationEngine(nonLiveCfg, new FireDisasterModule());
        var live = new SimulationEngine(liveCfg, new FireDisasterModule());

        Assert.Equal(1.0f, nonLive.EffectivePreDisasterTimeScale, precision: 3);
        Assert.Equal(2.5f, live.EffectivePreDisasterTimeScale, precision: 3);
        // v1.6.6：ThoughtDeltaHours 严格对齐 PreDisasterThoughtBudget，避免 2.5x 提前截断到 usedBudgetRatio=0.40
        Assert.Equal(nonLive.ThoughtDeltaHours, live.ThoughtDeltaHours, precision: 4);

        // 配额时钟下：直播模式同样跑满 160/160 完整思考配额（usedBudgetRatio=1.0），节奏加速改由调度器发车间隔实现
        live.UseThoughtQuotaClock = true;
        int ticks = 0;
        while (live.RemainingCountdownHours > 0f && ticks < 200)
        {
            live.AdvancePreDisasterThoughtClock();
            ticks++;
        }
        Assert.Equal(0f, live.RemainingCountdownHours);
        Assert.Equal(live.PreDisasterThoughtBudget, ticks);

        // 物理时钟下：灾前 2.5x 加速，灾后 1.0x 原速
        var livePhysCfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9102);
        livePhysCfg.LiveBroadcastMode = true;
        livePhysCfg.PreDisasterTimeScale = 2.5f;
        var livePhys = new SimulationEngine(livePhysCfg, new FireDisasterModule());
        livePhys.UseThoughtQuotaClock = false;

        float baseHoursPerSec = 0.05f;
        float beforePre = livePhys.RemainingCountdownHours;
        livePhys.Step(1.0f, simHoursPerSec: baseHoursPerSec);
        Assert.Equal(baseHoursPerSec * 2.5f, beforePre - livePhys.RemainingCountdownHours, precision: 3);

        // 进入灾后（T <= 0）后不得再乘 2.5x
        var postCfg = new WorldScaleConfig
        {
            Preset = WorldPreset.SmallTown,
            Seed = 9103,
            MapSizeMeters = 580f,
            PopulationCount = 12,
            VehicleCount = 4,
            CountdownHours = 0f,
            PostDisasterHours = 16f,
            PureAiMode = true,
            LiveBroadcastMode = true,
            PreDisasterTimeScale = 2.5f
        };
        var postEng = new SimulationEngine(postCfg, new FireDisasterModule());
        postEng.UseThoughtQuotaClock = false;
        float beforePost = postEng.ElapsedSimHours;
        postEng.Step(1.0f, simHoursPerSec: baseHoursPerSec);
        Assert.Equal(baseHoursPerSec, postEng.ElapsedSimHours - beforePost, precision: 3);
        Assert.Equal(-baseHoursPerSec, postEng.RemainingCountdownHours, precision: 3);
    }

    [Fact]
    public void LiveBroadcastMode_SpeedsUpStoryBuildingsAndClueSharing_PreservesDrama()
    {
        var baseCfg = WorldScaleConfig.CreatePureAiTown(24, seed: 9201);
        var liveCfg = WorldScaleConfig.CreatePureAiTown(24, seed: 9201);
        liveCfg.LiveBroadcastMode = true;
        liveCfg.PreDisasterTimeScale = 2.5f;

        var baseEng = new SimulationEngine(baseCfg, new FireDisasterModule());
        var liveEng = new SimulationEngine(liveCfg, new FireDisasterModule());

        Assert.Equal(1.0f, baseEng.CrisisDurationMultiplier, precision: 3);
        Assert.Equal(0.60f, liveEng.CrisisDurationMultiplier, precision: 3);
        Assert.Equal(48f, liveEng.OrganicClueBroadcastRadiusMeters, precision: 1);

        // 提高基础利他倾向的同时保留少数低利他/高怀疑市民制造冲突
        float baseAvgAltr = baseEng.Agents.Average(a => a.Traits.Altruism);
        float liveAvgAltr = liveEng.Agents.Average(a => a.Traits.Altruism);
        Assert.True(liveAvgAltr > baseAvgAltr, $"liveAvgAltr={liveAvgAltr:F3} should exceed baseAvgAltr={baseAvgAltr:F3}");
        Assert.Contains(liveEng.Agents, a => a.Traits.Altruism < 0.30f || a.Traits.Skepticism >= 0.72f);

        // 变电塔抢修速度在直播紧凑模式下缩短 ~40%
        baseEng.StoryBuildings.DamagePowerStation(baseEng.Layout, 100f, "测试断电", 1f, null);
        liveEng.StoryBuildings.DamagePowerStation(liveEng.Layout, 100f, "测试断电", 1f, null);
        var baseWorker = baseEng.Agents[0];
        var liveWorker = liveEng.Agents[0];
        baseWorker.Role = AgentRole.Engineer;
        liveWorker.Role = AgentRole.Engineer;
        baseWorker.X = baseEng.Layout.PowerStationPoint.X;
        baseWorker.Z = baseEng.Layout.PowerStationPoint.Z;
        liveWorker.X = liveEng.Layout.PowerStationPoint.X;
        liveWorker.Z = liveEng.Layout.PowerStationPoint.Z;
        baseWorker.VehicleId = null; baseWorker.ShelteredInId = null;
        liveWorker.VehicleId = null; liveWorker.ShelteredInId = null;

        baseEng.StoryBuildings.Step(baseEng.Layout, new[] { baseWorker }, Array.Empty<VehicleAgent>(), null, 10f, 1f, 1.0f, false, "", 0f, 0f, null, compactLivePacing: false);
        liveEng.StoryBuildings.Step(liveEng.Layout, new[] { liveWorker }, Array.Empty<VehicleAgent>(), null, 10f, 1f, 1.0f, false, "", 0f, 0f, null, compactLivePacing: true);
        Assert.True(liveEng.StoryBuildings.PowerIntegrity > baseEng.StoryBuildings.PowerIntegrity * 1.5f);

        // 有机线索共享：覆盖 48m 内与同阵营远程同伴，排除 [已证伪] 假线索与离城市民
        var src = liveEng.Agents[0];
        var near = liveEng.Agents[1];
        var farTeam = liveEng.Agents[2];
        var farStrang = liveEng.Agents[3];
        src.IsKol = true;
        src.X = 0f; src.Z = 0f; src.ShelteredInId = null;
        near.X = 40f; near.Z = 0f; near.ShelteredInId = null; near.FollowingKolId = null;
        farTeam.X = 180f; farTeam.Z = 180f; farTeam.ShelteredInId = null; farTeam.FollowingKolId = src.Id;
        farStrang.X = -180f; farStrang.Z = -180f; farStrang.ShelteredInId = null; farStrang.FollowingKolId = null;

        int shared = liveEng.BroadcastOrganicClueToNearbyAndTeam(src, "海湾西南闸门需双人物理校准");
        Assert.True(shared >= 2);
        Assert.Contains("海湾西南闸门需双人物理校准", near.KnownClues);
        Assert.Contains("海湾西南闸门需双人物理校准", farTeam.KnownClues);
        Assert.DoesNotContain("海湾西南闸门需双人物理校准", farStrang.KnownClues);
        Assert.Equal(0, liveEng.BroadcastOrganicClueToNearbyAndTeam(src, "[已证伪] 虚假坐标线索"));
    }

    [Fact]
    public void LiveHoardingSuppression_AndDynamicBottleneckHint_RespectRedlines()
    {
        var nonLiveCfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9301);
        var liveCfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9301);
        liveCfg.LiveBroadcastMode = true;
        liveCfg.PreDisasterTimeScale = 2.5f;

        var nonLive = new SimulationEngine(nonLiveCfg, new FireDisasterModule());
        var live = new SimulationEngine(liveCfg, new FireDisasterModule());

        nonLive.Agents[0].SuppliesDays = 1.8f;
        live.Agents[0].SuppliesDays = 1.8f;
        Assert.False(nonLive.ShouldSuppressRedundantHoarding(nonLive.Agents[0]));
        Assert.True(live.ShouldSuppressRedundantHoarding(live.Agents[0]));

        live.Agents[0].SuppliesDays = 1.2f;
        Assert.False(live.ShouldSuppressRedundantHoarding(live.Agents[0]));

        // 动态 user JSON 瓶颈提示：给专家/协作市民显示坐标与主导者，给低利他非专业路人返回 null
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("极寒磁暴", live.Agents, 9301);
        plan.EnsureSpecCompliance(CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier3_CityExtinction), live.Agents, 9301);
        live.InstallCrisisPlan(plan);
        var specialist = live.Agents[0];
        specialist.Role = AgentRole.Engineer;
        specialist.Occupation = "结构工程师";
        specialist.Traits.Altruism = 0.70f;
        specialist.IsKol = false;
        specialist.FollowingKolId = null;

        var loner = live.Agents[1];
        loner.Role = AgentRole.Civilian;
        loner.Occupation = "自由插画师";
        loner.Traits.Altruism = 0.15f;
        loner.IsKol = false;
        loner.FollowingKolId = null;
        loner.IsPovProtagonist = false;

        string? specHint = LLMScheduler.BuildCrisisBottleneckForNpc(live, specialist);
        string? lonerHint = LLMScheduler.BuildCrisisBottleneckForNpc(live, loner);
        Assert.False(string.IsNullOrWhiteSpace(specHint));
        Assert.Contains("步", specHint!);
        Assert.True(specHint.Length <= 92);
        Assert.Null(lonerHint);

        // 红线硬锁：StaticSingleStreamingSystemPrompt SHA-256 与 runs_summary.csv 41 列结构不变
        byte[] promptBytes = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        string actualSha = Convert.ToHexString(SHA256.HashData(promptBytes));
        Assert.Equal(LockedStaticPromptSha256, actualSha);
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
