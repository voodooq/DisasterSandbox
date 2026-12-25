using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class InteractiveKolConsensusTests
{
    private sealed class PerNpcStreamHandler : HttpMessageHandler
    {
        private readonly Dictionary<int, string> _replyByNpcId;
        public Dictionary<int, string> CapturedByNpcId { get; } = new();

        public PerNpcStreamHandler(Dictionary<int, string> replyByNpcId) => _replyByNpcId = replyByNpcId;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int npcId = -1;
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            if (!string.IsNullOrEmpty(body))
            {
                using var outer = JsonDocument.Parse(body);
                string uText = outer.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
                using var uDoc = JsonDocument.Parse(uText);
                npcId = uDoc.RootElement.GetProperty("me").GetProperty("id").GetInt32();
                CapturedByNpcId[npcId] = uText;
            }

            string content = _replyByNpcId.TryGetValue(npcId, out string? r)
                ? r
                : $"{{\"id\":{npcId},\"monologue\":\"先观察局势再定\",\"speech\":\"\",\"chosenAction\":\"LiveNormally\",\"followKolId\":-1,\"sticker\":\"skeptic_eye\"}}";

            string sse = "data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content } } }
            }) + "\n\ndata: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public void KolConsensus_SingleProposalDoesNotSelfCrown_PeerEndorsementCreatesRealKol()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 810, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var a = engine.Agents[0];
        var b = engine.Agents[1];

        // 1. 仅 A 自己发起倡议：绝不能空手秒变光杆 KOL！
        var prop = engine.Kols.RegisterInitiativeProposal(a, "守望互助团", "一起分工搜粮共度难关", null, engine.Agents, 1.0f, engine.Grid);
        Assert.Equal(KolSystem.LeadershipConsensusOutcome.ProposalRegistered, prop);
        Assert.False(a.IsKol);
        Assert.Equal("守望互助团", a.ProposedInitiativeTitle);
        Assert.Single(KolSystem.GetActiveCandidates(engine.Agents));

        // 2. B 通过交互响应支持 A：共识达成，A 正式成为 KOL 且 B 成为首批追随者，公粮来自协作筹集而非凭空 22 份！
        var end = engine.Kols.RecordPeerEndorsement(b, a, engine.Agents, 2.0f, engine.Grid);
        Assert.Equal(KolSystem.LeadershipConsensusOutcome.EmergedAsKolByConsensus, end);
        Assert.True(a.IsKol);
        Assert.Equal("守望互助团", KolSystem.GetKolDoctrineTitle(a));
        Assert.Equal(a.Id, b.FollowingKolId);
        Assert.Equal(1, a.FollowerCount);
        Assert.InRange(a.FactionSupplies, 4.0f, 10.0f);
    }

    [Fact]
    public void KolConsensus_TwoPeersEndorseUnassumingExpert_ElectsKol_AndKolCanStepDownToGoSolo()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 811, maxKols: 5);
        var engine = new SimulationEngine(cfg, new PlagueDisasterModule());
        var expert = engine.Agents[2];
        var p1 = engine.Agents[3];
        var p2 = engine.Agents[4];

        // 专家自己从未自荐：第 1 票仅记录推举，第 2 票众望所归共识加冕！
        var r1 = engine.Kols.RecordPeerEndorsement(p1, expert, engine.Agents, 1.0f, engine.Grid);
        Assert.Equal(KolSystem.LeadershipConsensusOutcome.EndorsementRecorded, r1);
        Assert.False(expert.IsKol);
        Assert.Single(expert.EndorserNpcIds);

        var r2 = engine.Kols.RecordPeerEndorsement(p2, expert, engine.Agents, 2.0f, engine.Grid);
        Assert.Equal(KolSystem.LeadershipConsensusOutcome.EmergedAsKolByConsensus, r2);
        Assert.True(expert.IsKol);
        Assert.Equal(2, expert.FollowerCount);
        Assert.Equal(expert.Id, p1.FollowingKolId);
        Assert.Equal(expert.Id, p2.FollowingKolId);

        // 专家决定卸任解散回归单打独斗：所有成员恢复自由身！
        Assert.True(engine.Kols.StepDownKol(expert, engine.Agents, 5.0f, engine.Grid));
        Assert.False(expert.IsKol);
        Assert.True(expert.DeclinedLeadership);
        Assert.Null(p1.FollowingKolId);
        Assert.Null(p2.FollowingKolId);
        Assert.Equal(0, expert.FollowerCount);
    }

    [Fact]
    public async Task LLMScheduler_InteractiveConsensus_SupportsBothSoloAndPeerElectedKolWithoutKolSlotsBias()
    {
        var replies = new Dictionary<int, string>
        {
            // NPC 0 发起倡议（在 RequirePeerConsensusForKol=true 下暂不成 KOL）
            [0] = "{\"id\":0,\"monologue\":\"我想提议大家一起找水找药\",\"speech\":\"有人愿意跟我组队互助吗？\",\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"becomeKol\":true,\"doctrineName\":\"清源互助队\",\"manifesto\":\"一起找水源互相照应\",\"sticker\":\"salute_rally\"}",
            // NPC 1 看到 leaderCandidates 后选择单打独斗（不推举不入伙）
            [1] = "{\"id\":1,\"monologue\":\"人多嘴杂不如自己行动快\",\"speech\":\"我还是自己单干比较灵活！\",\"chosenAction\":\"HoardSupplies\",\"followKolId\":-1,\"sticker\":\"car_go\"}",
            // NPC 2 看到 leaderCandidates 后主动交互响应支持 NPC 0 -> 共识诞生正式 KOL！
            [2] = "{\"id\":2,\"monologue\":\"清源互助队方向靠谱，我支持0号带队\",\"speech\":\"我支持你带队，大家共度难关！\",\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"endorseNpcId\":0,\"replyToId\":0,\"sticker\":\"salute_rally\"}"
        };

        var handler = new PerNpcStreamHandler(replies);
        using var client = new DualTrackLLMClient(messageHandler: handler);
        using var scheduler = new LLMScheduler(client, new TriggerGateOptions { MinBatchSize = 1, MaxBatchSize = 1, MaxInFlightRequests = 1 })
        {
            Mode = LLMRunMode.LocalOllama,
            UseStreamingSingleMode = true,
            RequirePeerConsensusForKol = true
        };

        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 812, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        scheduler.ResetForNewSimulation(engine);

        async Task RunTargetNpcAsync(int npcId)
        {
            scheduler.Gate.Reset();
            scheduler.RequestPlayerFocusedNpc(npcId, "测试交互共决", forceBypassCooldown: true);
            int beforeCount = engine.Agents[npcId].AiDecisionCount;
            for (int t = 0; t < 60 && engine.Agents[npcId].AiDecisionCount == beforeCount; t++)
            {
                scheduler.Tick(engine, "城市特大火灾", 0.05f);
                await Task.Delay(15);
            }
        }

        // 1) NPC 0 发起倡议后，全场依然是 0 KOL（等待交互响应）
        await RunTargetNpcAsync(0);
        Assert.False(engine.Agents[0].IsKol);
        Assert.Equal("清源互助队", engine.Agents[0].ProposedInitiativeTitle);

        // 2) NPC 1 选择单打独斗：提示词中应包含 leaderCandidates 且绝不含诱导填坑的 kolSlotsLeft，全场仍为 0 KOL！
        await RunTargetNpcAsync(1);
        Assert.False(engine.Agents[0].IsKol);
        Assert.Null(engine.Agents[1].FollowingKolId);
        Assert.True(handler.CapturedByNpcId.TryGetValue(1, out string? uText));
        Assert.Contains("leaderCandidates", uText);
        Assert.Contains("清源互助队", uText);
        Assert.DoesNotContain("kolSlotsLeft", uText);

        // 3) NPC 2 交互推举/响应 NPC 0：立刻共识加冕正式 KOL！
        await RunTargetNpcAsync(2);
        Assert.True(engine.Agents[0].IsKol);
        Assert.Equal(0, engine.Agents[2].FollowingKolId);
        Assert.Equal(1, engine.Agents[0].FollowerCount);
        Assert.Null(engine.Agents[1].FollowingKolId); // NPC 1 依然自由单打独斗
    }
}
