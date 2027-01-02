using System.Net;
using System.Net.Sockets;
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
/// v1.5.0-p3 观众弹幕互动 L0 投票竞猜 + L1 物理诚实外源环境事件 + 本地 HTTP 网关确定性单元测试。
/// </summary>
public sealed class LiveInteractionGatewayTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public void NextRoundBallot_DeduplicatesOverrides_AndEnforcesWhitelists()
    {
        var ballot = new NextRoundBallot();
        Assert.False(ballot.SubmitVote("u1", "disaster_category", "invalid_cat", out _, out _));
        Assert.False(ballot.SubmitVote("u1", "unknown_field", "kaiju", out _, out _));

        Assert.True(ballot.SubmitVote("u1", "disaster_category", "natural", out string c1, out _));
        Assert.Equal("vote_accepted", c1);
        // 同一 viewerId 重复投票应覆盖旧选择而非累计两票
        Assert.True(ballot.SubmitVote("u1", "disaster_category", "kaiju", out string c2, out _));
        Assert.Equal("vote_updated", c2);
        Assert.True(ballot.SubmitVote("u2", "disaster_category", "kaiju", out _, out _));

        var res = ballot.ResolveWinningConfig();
        Assert.True(res.HasCategoryVote);
        Assert.Equal("kaiju", res.DisasterCategory);
        Assert.Equal(2, res.TotalVotes);
    }

    [Fact]
    public void NextRoundBallot_TieAndEmpty_FallbackToDefaults_AndResetClears()
    {
        var ballot = new NextRoundBallot();
        var empty = ballot.ResolveWinningConfig(defaultCategory: "mixed", defaultIntensity: "high");
        Assert.False(empty.HasCategoryVote);
        Assert.Equal("mixed", empty.DisasterCategory);

        ballot.SubmitVote("u1", "saboteur_mode", "fixed2", out _, out _);
        ballot.SubmitVote("u2", "saboteur_mode", "random", out _, out _);
        var tied = ballot.ResolveWinningConfig(defaultSaboteur: "off");
        Assert.False(tied.HasSaboteurVote);
        Assert.Equal("off", tied.SaboteurMode);

        ballot.ResetForNextRound();
        Assert.Equal(0, ballot.ResolveWinningConfig().TotalVotes);
    }

    [Fact]
    public void RoundPredictionBook_AcceptsBeforeClose_AndRejectsAtOrBelow2Hours()
    {
        var book = new RoundPredictionBook();
        var guard = new BroadcastContentGuard();

        Assert.True(book.SubmitPrediction(5.0f, "u1", "小明", "victory", -1, guard, out string c1, out _));
        Assert.Equal("prediction_accepted", c1);
        Assert.False(book.SubmitPrediction(2.0f, "u2", "小红", "defeat", -1, guard, out string c2, out _));
        Assert.Equal("BettingClosed", c2);
        Assert.False(book.SubmitPrediction(0.5f, "u3", "小李", "survivor", 0, guard, out string c3, out _));
        Assert.Equal("BettingClosed", c3);
        Assert.Equal(1, book.ParticipantCount);
    }

    [Fact]
    public void RoundPredictionBook_SettlesHitRate_AndSanitizesNicknames()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 6101, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var book = new RoundPredictionBook();
        var guard = new BroadcastContentGuard();

        book.SubmitPrediction(10f, "u1", "赌博王小明", "defeat", -1, guard, out _, out _);
        book.SubmitPrediction(10f, "u2", "守城者", "survivor", engine.Agents[0].Id, guard, out _, out _);
        book.SubmitPrediction(10f, "u3", "乐观派", "victory", -1, guard, out _, out _);

        // 模拟 0 人存活的失败结局：u1(defeat) 命中，u2(押0号存活) 与 u3(victory) 均未中
        foreach (var a in engine.Agents)
        {
            a.Health = 0f;
            a.CurrentAction = ActionType.Dead;
        }
        engine.Step(0.1f);

        var settlement = book.Settle(engine, guard);
        Assert.Equal(3, settlement.TotalParticipants);
        Assert.Equal(1, settlement.CorrectCount);
        Assert.InRange(settlement.HitRatePct, 33f, 34f);
        Assert.DoesNotContain("赌博", settlement.SummaryText);
        Assert.DoesNotContain("赌博", settlement.TopWinners[0]);
    }

    [Fact]
    public void L1EnvironmentEvents_DisabledByDefault_AndCausesZeroSideEffects()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 6201, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var guard = new BroadcastContentGuard();
        var l1 = new L1EnvironmentEventEngine { Enabled = false };
        float beforeFood = engine.SupermarketStockDays;

        var res = l1.ApplyEvent(engine, guard, null, "e1", "supply_airdrop", -1, "");
        Assert.False(res.Accepted);
        Assert.Equal("Disabled", res.Code);
        Assert.Equal(beforeFood, engine.SupermarketStockDays);
        Assert.Equal(0, l1.UsedEventsThisRun);
    }

    [Fact]
    public void L1EnvironmentEvents_ApplyAllThreePhysicallyHonestEvents()
    {
        double fakeClock = 1000.0;
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 6202, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var guard = new BroadcastContentGuard();
        var bus = new BroadcastEventBus();
        var l1 = new L1EnvironmentEventEngine(() => fakeClock) { Enabled = true, GlobalCooldownSec = 10f, CategoryCooldownSec = 20f, MaxEventsPerRun = 3 };

        // 1. 广场空投有限口粮：仅补超市库存，不直接给市民回血
        var npc = engine.Agents[0];
        npc.Health = 0.55f;
        float foodBefore = engine.SupermarketStockDays;
        var r1 = l1.ApplyEvent(engine, guard, bus, "evt-air", "supply_airdrop", -1, "");
        Assert.True(r1.Accepted);
        Assert.Equal(foodBefore + L1EnvironmentEventEngine.DefaultAirdropFoodDays, engine.SupermarketStockDays, 2);
        Assert.Equal(0.55f, npc.Health, 3);

        // 2. 局部断电：变电预警塔离线（可后续修复）
        fakeClock += 15.0;
        var r2 = l1.ApplyEvent(engine, guard, bus, "evt-blk", "localized_blackout", -1, "");
        Assert.True(r2.Accepted);
        Assert.False(engine.StoryBuildings.PowerOnline);

        // 3. 匿名线索纸条：敏感词脱敏并截断至 <= 40 字，写入动态线索/记忆
        fakeClock += 15.0;
        string longRawTip = "别去东门那里疑似有赌博团伙出没并且线路异常请立刻核查变电站压力读数以及水源污染风险";
        var r3 = l1.ApplyEvent(engine, guard, bus, "evt-tip", "anonymous_tip_note", npc.Id, longRawTip);
        Assert.True(r3.Accepted);
        string addedClue = Assert.Single(npc.KnownClues, c => c.StartsWith("[匿名纸条] "));
        string clueBody = addedClue.Substring("[匿名纸条] ".Length);
        Assert.True(clueBody.Length <= L1EnvironmentEventEngine.MaxTipLengthChars);
        Assert.DoesNotContain("赌博", clueBody);
        Assert.Equal(0, r3.RemainingQuota);
    }

    [Fact]
    public void L1EnvironmentEvents_EnforcesIdempotency_Cooldowns_AndMaxQuota()
    {
        double fakeClock = 100.0;
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 6203, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var guard = new BroadcastContentGuard();
        var l1 = new L1EnvironmentEventEngine(() => fakeClock) { Enabled = true, GlobalCooldownSec = 180f, CategoryCooldownSec = 300f, MaxEventsPerRun = 3 };

        Assert.True(l1.ApplyEvent(engine, guard, null, "dup-1", "supply_airdrop", -1, "").Accepted);
        // 相同 eventId 拦截重放
        Assert.Equal("Duplicate", l1.ApplyEvent(engine, guard, null, "dup-1", "supply_airdrop", -1, "").Code);
        // 全局冷却 180s 内拦截不同事件
        fakeClock += 100.0;
        Assert.Equal("GlobalCooldown", l1.ApplyEvent(engine, guard, null, "evt-2", "localized_blackout", -1, "").Code);
        // 过全局冷却 180s 但未过同类冷却 300s
        fakeClock += 90.0;
        Assert.Equal("CategoryCooldown", l1.ApplyEvent(engine, guard, null, "evt-3", "supply_airdrop", -1, "").Code);
        // 过同类冷却 300s 后允许
        fakeClock += 120.0;
        Assert.True(l1.ApplyEvent(engine, guard, null, "evt-4", "supply_airdrop", -1, "").Accepted);
        fakeClock += 310.0;
        Assert.True(l1.ApplyEvent(engine, guard, null, "evt-5", "anonymous_tip_note", engine.Agents[0].Id, "注意避开北坡火点").Accepted);
        // 达单局 3 次上限
        fakeClock += 400.0;
        Assert.Equal("QuotaExceeded", l1.ApplyEvent(engine, guard, null, "evt-6", "supply_airdrop", -1, "").Code);
    }

    [Fact]
    public async Task LocalLiveEventGateway_HealthAuthMalformedQueueAndGracefulStop()
    {
        int port = GetFreeLoopbackPort();
        using var gateway = new LocalLiveEventGateway(
            host: "127.0.0.1",
            port: port,
            authToken: "secret-test-token",
            healthJsonProvider: () => "{\"ok\":true,\"l1Enabled\":true}");
        gateway.Start();

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // 1. GET /health
        var healthRes = await http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);
        Assert.Contains("l1Enabled", await healthRes.Content.ReadAsStringAsync());

        // 2. 错误 X-Live-Token -> 401
        var unauthReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/l1/event")
        {
            Content = new StringContent("{\"eventId\":\"e1\",\"eventType\":\"supply_airdrop\"}", Encoding.UTF8, "application/json")
        };
        unauthReq.Headers.Add("X-Live-Token", "wrong-token");
        var unauthRes = await http.SendAsync(unauthReq);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);

        // 3. 畸形 JSON -> 400
        var badRes = await http.PostAsync("/api/v1/l0/vote", new StringContent("{bad json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);

        // 4. 合法 L0 投票与 L1 事件入队并可被主线程安全消费
        var voteRes = await http.PostAsync("/api/v1/l0/vote",
            new StringContent("{\"viewerId\":\"v1\",\"category\":\"disaster_category\",\"option\":\"kaiju\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, voteRes.StatusCode);

        var okL1Req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/l1/event")
        {
            Content = new StringContent("{\"eventId\":\"e-ok\",\"eventType\":\"supply_airdrop\"}", Encoding.UTF8, "application/json")
        };
        okL1Req.Headers.Add("X-Live-Token", "secret-test-token");
        var okL1Res = await http.SendAsync(okL1Req);
        Assert.Equal(HttpStatusCode.Accepted, okL1Res.StatusCode);

        Assert.True(gateway.TryDequeueCommand(out var cmd1) && cmd1!.Kind == LiveGatewayCommandKind.L0Vote);
        Assert.True(gateway.TryDequeueCommand(out var cmd2) && cmd2!.Kind == LiveGatewayCommandKind.L1Event);

        // 5. 优雅 Stop 释放端口
        gateway.Stop();
        Assert.False(gateway.IsRunning);
    }

    [Fact]
    public async Task LocalLiveEventGateway_RejectsOversizedPayload_AndDefaultsOff()
    {
        Assert.False(LocalLiveEventGateway.ResolveEnabledFromEnv(null));
        Assert.False(LocalLiveEventGateway.ResolveEnabledFromEnv("0"));
        Assert.True(LocalLiveEventGateway.ResolveEnabledFromEnv("1"));

        int port = GetFreeLoopbackPort();
        using var gateway = new LocalLiveEventGateway("127.0.0.1", port);
        gateway.Start();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        string huge = "{\"viewerId\":\"v1\",\"category\":\"disaster_category\",\"option\":\"" + new string('a', 9000) + "\"}";
        var res = await http.PostAsync("/api/v1/l0/vote", new StringContent(huge, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        gateway.Stop();
    }

    [Fact]
    public async Task LocalLiveEventGateway_SupportsL0Focus_AndAdminCommandFailClosed()
    {
        // 1. 未设置 Token 时 /api/v1/admin/command 必须 fail-closed 返回 403，/api/v1/l0/focus 仍可用
        int openPort = GetFreeLoopbackPort();
        using (var noTokenGw = new LocalLiveEventGateway("127.0.0.1", openPort))
        {
            noTokenGw.Start();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{openPort}") };

            var adminDenied = await http.PostAsync("/api/v1/admin/command",
                new StringContent("{\"action\":\"cam\",\"value\":\"overview\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, adminDenied.StatusCode);

            var focusOk = await http.PostAsync("/api/v1/l0/focus",
                new StringContent("{\"viewerId\":\"v1\",\"nickname\":\"路人\",\"targetName\":\"林医生\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, focusOk.StatusCode);
            Assert.True(noTokenGw.TryDequeueCommand(out var fCmd) && fCmd!.Kind == LiveGatewayCommandKind.L0Focus);
            Assert.Equal("林医生", fCmd.ValueOrTip);
            noTokenGw.Stop();
        }

        // 2. 设置 Token 后：错 Token -> 401，非法 action -> 400，合法 cam/say/next -> 202
        int authPort = GetFreeLoopbackPort();
        string unitHeaderVal = $"unit-{Guid.NewGuid():N}";
        using (var authGw = new LocalLiveEventGateway("127.0.0.1", authPort, unitHeaderVal))
        {
            authGw.Start();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{authPort}") };

            var badTok = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/command")
            {
                Content = new StringContent("{\"action\":\"cam\",\"value\":\"overview\"}", Encoding.UTF8, "application/json")
            };
            badTok.Headers.Add("X-Live-Token", "wrong");
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(badTok)).StatusCode);

            var badAct = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/command")
            {
                Content = new StringContent("{\"action\":\"kill_all\",\"value\":\"now\"}", Encoding.UTF8, "application/json")
            };
            badAct.Headers.Add("X-Live-Token", unitHeaderVal);
            Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(badAct)).StatusCode);

            var okSay = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/command")
            {
                Content = new StringContent("{\"action\":\"say\",\"value\":\"欢迎来到灾变沙盒直播间\"}", Encoding.UTF8, "application/json")
            };
            okSay.Headers.Add("X-Live-Token", unitHeaderVal);
            Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(okSay)).StatusCode);
            Assert.True(authGw.TryDequeueCommand(out var aCmd) && aCmd!.Kind == LiveGatewayCommandKind.AdminCommand);
            Assert.Equal("say", aCmd.CategoryOrType);
            authGw.Stop();
        }
    }

    [Fact]
    public void AutoDirector_ViewerLowPriorityFocus_NeverPreemptsP0OrP1()
    {
        var director = new AutoDirector();
        director.FocusScheduler.Submit(new DirectorFocusRequest(
            DirectorFocusPriority.P1_Highlight, "pov_crisis:0", 0, 10f, 10f, 5.5f, "高光危机", IsPovProtagonist: true), out _);

        Assert.True(director.RequestViewerLowPriorityFocus(3, "小王", 40f, 50f));
        Assert.Equal(DirectorFocusPriority.P1_Highlight, director.FocusScheduler.Current!.Priority);
        Assert.Equal(0, director.FocusScheduler.Current.TargetNpcId);
    }

    [Fact]
    public void CoreRedlines_PromptSha256AndCsv41Columns_RemainLocked()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        Assert.Equal(LockedStaticPromptSha256, Convert.ToHexString(SHA256.HashData(utf8)));
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
