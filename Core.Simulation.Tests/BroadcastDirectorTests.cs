using System.Net;
using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// V1（微缩战场电影级视觉升级）+ P2（16:9 横屏纯净观演与 26° 长焦自动导播）专项回归测试：
/// 覆盖 26° 长焦单一数据源标尺、6 类地貌主题解析与低饱和风化区间、有界环形复用池上限、
/// 事件总线 S/A/B/C/D 分级限流合并、自动导播防鬼畜冷却与民意去重投票、电影字幕停留时长、
/// 合规文案去敏（零“押注/竞猜/#猜”）、零扣时解说复用 CloudApiKeyRing 与 StaticSingleStreamingSystemPrompt 字节级零变动。
/// </summary>
public sealed class BroadcastDirectorTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void MiniatureBattlefieldConfig_TelephotoAndShadowBudgets_MatchV1Spec()
    {
        Assert.Equal(26.0f, MiniatureBattlefieldConfig.TelephotoFovDeg);
        Assert.InRange(MiniatureBattlefieldConfig.DistanceScaleFactor, 2.25f, 2.50f);
        Assert.InRange(MiniatureBattlefieldConfig.CloseupZoomMeters, 95f, 105f);
        Assert.InRange(MiniatureBattlefieldConfig.MidZoomMeters, 115f, 145f);
        Assert.InRange(MiniatureBattlefieldConfig.OverviewZoomMeters, 305f, 338f);
        Assert.True(MiniatureBattlefieldConfig.ShadowMaxDistanceMeters >= 420f);
        Assert.Equal(4, MiniatureBattlefieldConfig.ShadowCascadeCount);
        Assert.InRange(MiniatureBattlefieldConfig.SunPitchDeg, 28f, 35f);
        Assert.Equal(100, MiniatureBattlefieldConfig.MaxPermanentScorchCraters);
        Assert.Equal(400, MiniatureBattlefieldConfig.MaxPermanentRubblePieces);
    }

    [Fact]
    public void BiomeTheme_ResolvesAllMajorDisasters_AndWeatheringDesaturates25To35Percent()
    {
        var snow = MiniatureBattlefieldConfig.ResolveBiomeTheme(new IDisasterModule[]
        {
            new ProceduralDisasterModule(new DynamicDisasterProfile
            {
                Name = "极寒暴风雪",
                ThermalExtreme = 0.85f,
                FireHeat = 0.0f
            }, seed: 42)
        });
        Assert.Equal(BiomeThemeKind.BlizzardSnow, snow.Kind);
        Assert.True(snow.WorldCoverAmount >= 0.50f);

        var desert = MiniatureBattlefieldConfig.ResolveBiomeTheme(new IDisasterModule[] { new WarBombingModule() });
        Assert.Equal(BiomeThemeKind.DesertArid, desert.Kind);

        var ash = MiniatureBattlefieldConfig.ResolveBiomeTheme(new IDisasterModule[] { new FireDisasterModule() });
        Assert.Equal(BiomeThemeKind.ScorchedAsh, ash.Kind);

        var blight = MiniatureBattlefieldConfig.ResolveBiomeTheme(new IDisasterModule[] { new PlagueDisasterModule() });
        Assert.Equal(BiomeThemeKind.ToxicBlight, blight.Kind);

        var ion = MiniatureBattlefieldConfig.ResolveBiomeTheme(new IDisasterModule[] { new AlienInvasionModule() });
        Assert.Equal(BiomeThemeKind.IonStorm, ion.Kind);

        var temperate = MiniatureBattlefieldConfig.ResolveBiomeTheme(Array.Empty<IDisasterModule>());
        Assert.Equal(BiomeThemeKind.Temperate, temperate.Kind);

        // 验证鲜艳塑料纯红在任意地貌风化下饱和度显著降低（25%~35% 区间）
        var brightRed = new RgbColor(1.0f, 0.10f, 0.10f);
        foreach (BiomeThemeKind kind in Enum.GetValues<BiomeThemeKind>())
        {
            var preset = MiniatureBattlefieldConfig.GetPreset(kind);
            Assert.InRange(preset.DesaturationAmount, 0.25f, 0.35f);
            var weathered = MiniatureBattlefieldConfig.ApplyWeathering(brightRed, preset);
            Assert.True(weathered.R - weathered.G < brightRed.R - brightRed.G);
        }
    }

    [Fact]
    public void BoundedRingBuffer_EnforcesHardCapsForCratersAndRubble()
    {
        var craters = new BoundedRingBuffer<int>(MiniatureBattlefieldConfig.MaxPermanentScorchCraters);
        for (int i = 0; i < 260; i++) craters.Push(i);
        Assert.Equal(100, craters.Count);
        Assert.Equal(260, craters.TotalWritten);
        Assert.Equal(259, craters[59]); // 259 % 100 == 59

        var rubble = new BoundedRingBuffer<int>(MiniatureBattlefieldConfig.MaxPermanentRubblePieces);
        for (int i = 0; i < 650; i++) rubble.Push(i);
        Assert.Equal(400, rubble.Count);
        Assert.Equal(650, rubble.TotalWritten);
    }

    [Fact]
    public void BroadcastEventBus_FiltersChatter_Throttles_Merges_AndEvictsLowestScore()
    {
        var bus = new BroadcastEventBus();

        // D 级日常杂音必须丢弃
        Assert.False(bus.TryPublishClassified("张伟 与 李芳 街头会面闲聊", 1, 0, 0, nowSec: 0f));
        Assert.Equal(0, bus.PendingCount);

        // 10s 内同类事件合并计数
        Assert.True(bus.TryPublishClassified("王强 不幸遇难", 2, 10, 10, nowSec: 1f));
        Assert.True(bus.TryPublishClassified("赵敏 不幸遇难", 3, 20, 20, nowSec: 3f));
        Assert.Equal(1, bus.PendingCount);

        // 每秒最多放行 1 条，出队带 ×2 合并计数
        Assert.True(bus.TryDequeueNext(nowSec: 4f, out var first));
        Assert.Equal(2, first.MergeCount);
        Assert.Contains("×2", first.FormattedHeadline, StringComparison.Ordinal);
        Assert.False(bus.TryDequeueNext(nowSec: 4.5f, out _));

        // 队列上限 5 条：填入 5 条 C 级事件后，S 级灾爆必须能顶掉最低分
        for (int i = 0; i < 5; i++)
            bus.Publish(new BroadcastEvent(BroadcastEventTier.C_Faction, 50 + i, $"cat_{i}", $"事件{i}", i, 0, 0, false, 6f));
        Assert.Equal(5, bus.PendingCount);
        Assert.True(bus.Publish(new BroadcastEvent(BroadcastEventTier.S_Cataclysm, 100, "cataclysm", "灾爆降临", -1, 0, 0, true, 6.2f)));
        Assert.Equal(5, bus.PendingCount);
        Assert.True(bus.TryDequeueNext(nowSec: 6.5f, out var top));
        Assert.Equal(BroadcastEventTier.S_Cataclysm, top.Tier);

        // 长快讯与中文括注必须完整保留（不再 22 字砍成 …）
        string fullLine = "线索突破(1/6)：建筑设计师朱忠厚 攻克【地质与水文异常溯源】（双人现场协同完成）";
        Assert.Equal(fullLine, BroadcastEventBus.ToCompactKillfeedLine(fullLine));
    }

    [Fact]
    public void AutoDirector_RespectsTelephotoZoom_Cooldown_ManualYield_AndViewerVoteDedup()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 42, maxKols: 5, DisasterIntensityPreset.HighRiskApocalypse, SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, disasters: new IDisasterModule[] { new FireDisasterModule() });
        var director = new AutoDirector();

        Assert.True(director.Tick(engine, 1.0f, preferredSpeakerNpcId: 0, out var firstShot));
        Assert.NotNull(firstShot);
        Assert.InRange(firstShot!.ZoomDistanceMeters, 52f, 338f);

        // 未满 10s 最短停留锁绝不切镜
        Assert.False(director.Tick(engine, 4.0f, preferredSpeakerNpcId: 1, out _));

        // 观众投票 30s 窗口去重：同 viewerId 连刷 5 次只算 1 票
        for (int i = 0; i < 5; i++)
            director.RecordViewerCameraVote("alice", ViewerCameraVoteTopic.Helipad);
        Assert.Equal(1, director.GetVoteCount(ViewerCameraVoteTopic.Helipad));

        director.RecordViewerCameraVote("bob", ViewerCameraVoteTopic.Helipad);
        director.RecordViewerCameraVote("carol", ViewerCameraVoteTopic.Helipad);
        Assert.Equal(3, director.GetVoteCount(ViewerCameraVoteTopic.Helipad));

        // 驻留满 10s+ 后响应 3 票停机坪点播（115m~145m 中景标尺）
        Assert.True(director.Tick(engine, 12.0f, preferredSpeakerNpcId: 2, out var voteShot));
        Assert.Equal(DirectorShotKind.HelipadFocus, voteShot!.Kind);
        Assert.InRange(voteShot.ZoomDistanceMeters, 115f, 145f);

        // 主播手动拖拽后退让 25s
        director.NotifyManualPanStarted();
        Assert.True(director.IsYieldedToManual);
        Assert.False(director.Tick(engine, 20.0f, preferredSpeakerNpcId: 3, out _));
        Assert.True(director.Tick(engine, 6.0f, preferredSpeakerNpcId: 3, out _));
        Assert.False(director.IsYieldedToManual);
    }

    [Fact]
    public void SubtitleQueue_AppliesReadingHoldFormula_AndRejectsNonFocalChatter()
    {
        var q = new SubtitleQueue();
        Assert.False(q.TryEnqueue(1, "路人甲", "今天天气不错", isFocalOrHighPriority: false));
        Assert.Null(q.ActiveSubtitle);

        // 24 字 → 24 * 0.18 = 4.32s > 3.2s
        string line = "停机坪油量只够一次起飞大家快去北山修阀";
        Assert.Equal(MathF.Max(3.2f, line.Length * 0.18f), SubtitleQueue.ComputeHoldDurationSeconds(line), 3);

        Assert.True(q.TryEnqueue(0, "★陈工", line, isFocalOrHighPriority: true));
        Assert.NotNull(q.ActiveSubtitle);
        q.Tick(2.0f);
        Assert.NotNull(q.ActiveSubtitle);
        q.Tick(3.0f);
        Assert.Null(q.ActiveSubtitle);
    }

    [Fact]
    public void BroadcastStateBuilder_UsesCompliantCopy_AndHidesMysteryTabWhenSaboteurOff()
    {
        var cfgOff = WorldScaleConfig.CreatePureAiTown(24, seed: 77, maxKols: 5, DisasterIntensityPreset.HighRiskApocalypse, SaboteurMode.Off);
        var engineOff = new SimulationEngine(cfgOff, disasters: new IDisasterModule[] { new FireDisasterModule() });
        var slotsOff = BroadcastStateBuilder.BuildMysterySuspectSlots(engineOff);
        Assert.Empty(slotsOff);

        var snapOff = BroadcastStateBuilder.BuildSnapshot(engineOff, "烈火围城", slotsOff, flipPageIndex: 0, DateTimeOffset.Now);
        Assert.False(snapOff.ShowMysteryTab);
        Assert.Contains("AI实时推演沙盒·虚拟内容", snapOff.ComplianceBadgeText, StringComparison.Ordinal);
        Assert.DoesNotContain("押注", snapOff.FlipCardPageTitle, StringComparison.Ordinal);
        Assert.DoesNotContain("竞猜", snapOff.FlipCardPageTitle, StringComparison.Ordinal);
        Assert.DoesNotContain("#猜", snapOff.FlipCardPageTitle, StringComparison.Ordinal);

        var cfgOn = WorldScaleConfig.CreatePureAiTown(24, seed: 88, maxKols: 5, DisasterIntensityPreset.HighRiskApocalypse, SaboteurMode.FixedTwo);
        var engineOn = new SimulationEngine(cfgOn, disasters: new IDisasterModule[] { new FireDisasterModule() });
        var slotsOn = BroadcastStateBuilder.BuildMysterySuspectSlots(engineOn);
        Assert.Equal(6, slotsOn.Count);

        var snapOn = BroadcastStateBuilder.BuildSnapshot(engineOn, "烈火围城", slotsOn, flipPageIndex: 0, DateTimeOffset.Now);
        Assert.True(snapOn.ShowMysteryTab);
        Assert.Equal("🕵️ 全民破案 · 发 #查1~#6", snapOn.FlipCardPageTitle);
        Assert.DoesNotContain("押注", snapOn.FlipCardLine1, StringComparison.Ordinal);
        Assert.DoesNotContain("竞猜", snapOn.FlipCardLine1, StringComparison.Ordinal);
        Assert.DoesNotContain("#猜", snapOn.FlipCardLine1, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BroadcastCommentary_ReusesCloudKeyRing_AndCostsZeroThoughtBudget()
    {
        int calls = 0;
        var handler = new StubHttpHandler(req =>
        {
            calls++;
            var auth = req.Headers.Authorization?.Parameter;
            string json = auth == "nvapi-key-a"
                ? ""
                : "{\"choices\":[{\"message\":{\"content\":\"烈焰逼近城北主干道，市民正紧急抢修停机坪！\"}}]}";
            if (auth == "nvapi-key-a")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        var cloudEp = new LLMTrackEndpoint
        {
            BaseUrl = "https://integrate.api.nvidia.com/v1",
            ApiKeys = new[] { "nvapi-key-a", "nvapi-key-b" },
            Model = "meta/llama-3.1-70b-instruct",
            Timeout = TimeSpan.FromSeconds(5)
        };
        using var client = new DualTrackLLMClient(
            cloud: cloudEp,
            messageHandler: handler,
            delayAsyncProvider: (_, _) => Task.CompletedTask);

        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 91, maxKols: 5, DisasterIntensityPreset.HighRiskApocalypse, SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, disasters: new IDisasterModule[] { new FireDisasterModule() });
        engine.UseThoughtQuotaClock = true;
        float cdBefore = engine.RemainingCountdownHours;
        int decisionsBefore = engine.TotalAiDecisionsCount;

        string? commentary = await client.GenerateBroadcastCommentaryAsync(
            "烈火围城 | 距灾爆 28.0h",
            new[] { "城北仓库爆燃" },
            bilingual: false,
            LLMTrack.CloudHighQuality);

        Assert.Equal("烈焰逼近城北主干道，市民正紧急抢修停机坪！", commentary);
        Assert.Equal(2, calls); // Key#1 429 后当场无感切换 Key#2 成功
        Assert.Equal(cdBefore, engine.RemainingCountdownHours);
        Assert.Equal(decisionsBefore, engine.TotalAiDecisionsCount);
    }

    [Fact]
    public void StaticSingleStreamingSystemPrompt_Sha256RemainsLocked()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        string actual = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(LockedStaticPromptSha256, actual);
    }

    [Fact]
    public void AutoDirector_AvoidsBuildingOcclusion_AndAssignsDollyOrbitForActionShots()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 55, maxKols: 5, DisasterIntensityPreset.HighRiskApocalypse, SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, disasters: new IDisasterModule[] { new FireDisasterModule() });

        // 挑选一栋摩天楼南侧 22m 处的焦点，默认朝南(yaw=0)视线应无遮挡，而穿过摩天楼朝北(yaw=π)应被明显判为遮挡
        var tower = engine.Layout.Buildings.FirstOrDefault(b => b.Kind == Core.Simulation.World.BuildingKind.Skyscraper);
        Assert.True(tower.HalfWidth > 0f);
        float tx = tower.CenterX;
        float tz = tower.CenterZ + tower.HalfDepth + 12f;
        float ty = tower.BaseY;

        float blockedScore = AutoDirector.ComputeOcclusionScore(
            engine.Layout, tx, tz, ty, yawRad: MathF.PI, pitchRad: 0.72f, distanceMeters: 110f);
        Assert.True(blockedScore > 0.5f, "Expected skyscraper directly between target and camera to report occlusion.");

        var (clearYaw, clearPitch, clearScore) = AutoDirector.ComputeOptimalClearView(
            engine.Layout, tx, tz, ty, preferredYawRad: MathF.PI, distanceMeters: 110f, basePitchRad: 0.72f);
        Assert.True(clearScore < blockedScore, "Expected optimal clear view to pick a less occluded angle or steeper pitch.");
        Assert.InRange(clearPitch, 0.34f, 0.72f);
        Assert.True(float.IsFinite(clearYaw));

        // 人物正在执行操作(Working)时，导播保持平滑电影滑轨推近单人特写(78m->52m)与俯仰压低，绝不主动持续旋转防眼晕
        engine.Agents[0].VisualPose = NpcVisualPose.Working;
        var director = new AutoDirector();
        Assert.True(director.Tick(engine, 1.0f, preferredSpeakerNpcId: 0, out var actionShot));
        Assert.NotNull(actionShot);
        Assert.Equal(0f, actionShot!.OrbitSpeedRadPerSec);
        Assert.Equal(DirectorShotKind.NpcCloseup, actionShot.Kind);
        Assert.InRange(actionShot.EndZoomDistanceMeters, 48f, 62f);
        Assert.True(actionShot.EndZoomDistanceMeters < actionShot.ZoomDistanceMeters);
        Assert.True(actionShot.EndPitchRad > 0f && actionShot.EndPitchRad < actionShot.PitchRad);

        // 字幕队列 14s 内去重拦截重复台词
        var subQ = new SubtitleQueue();
        Assert.True(subQ.TryEnqueue(1, "陈工", "快去北山修阀！", true));
        Assert.False(subQ.TryEnqueue(1, "陈工", "快去北山修阀", true));
        Assert.Equal(0, subQ.QueuedCount);

        // 顶部线索快照输出真实百分比
        Assert.NotNull(MiniatureBattlefieldConfig.SoloPortraitZoomMeters > 0 ? "ok" : null);
        var snap = BroadcastStateBuilder.BuildSnapshot(engine, "测试灾种", Array.Empty<BroadcastSuspectSlot>(), 0, DateTimeOffset.Now);
        Assert.InRange(snap.OverallCrisisProgressPct, 0f, 100f);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}
