using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class MutualAidAndAfflictionsTests
{
    private sealed class AidStreamHandler : HttpMessageHandler
    {
        public string LastUserText { get; private set; } = string.Empty;
        private readonly string _reply;

        public AidStreamHandler(string reply) => _reply = reply;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
            {
                string body = await request.Content.ReadAsStringAsync(cancellationToken);
                using var outer = JsonDocument.Parse(body);
                LastUserText = outer.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
            }

            string sse = "data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = _reply } } }
            }) + "\n\ndata: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public void UntreatedBleeding_ContinuouslyDrainsHealthUntilDeath_UnlessTreatedByMedic()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 920, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var patientA = engine.Agents[0];
        var patientB = engine.Agents[1];
        var medic = engine.Agents[2];

        // 放到远离医院且互不相邻的位置，确保 A 无人施救、B 获医生及时止血
        patientA.X = 240f; patientA.Z = 240f; patientA.Health = 0.20f; patientA.SuppliesDays = 4f;
        patientB.X = -240f; patientB.Z = 240f; patientB.Health = 0.40f; patientB.SuppliesDays = 4f;
        medic.X = -234f; medic.Z = 240f; medic.Health = 1.0f; medic.SuppliesDays = 4f;

        engine.InflictBleeding(patientA, 0.90f, "跌倒割破动脉");
        engine.InflictBleeding(patientB, 0.90f, "玻璃划伤小腿");

        // 医生及时对 B 施以止血包扎
        Assert.True(engine.ApplyNpcAidAction(medic, new NpcAidOrder("heal", patientB.Id, "压迫止血")));
        Assert.False(patientB.IsBleeding);
        Assert.True(patientB.Health > 0.55f);
        Assert.Equal(1, medic.TimesHelpedOthers);
        Assert.Equal(1, patientB.TimesRescued);
        Assert.Equal(medic.Id, patientB.LastSavedByNpcId);

        // 推进 20 秒，无人施救的 A 失血过多身亡
        for (int i = 0; i < 40; i++)
        {
            patientA.X = 240f;
            patientA.Z = 240f;
            engine.Step(0.5f, simHoursPerSec: 0.05f);
        }

        Assert.False(patientA.IsAlive);
        Assert.Equal(DeathCause.UntreatedBleeding, patientA.CauseOfDeath);
        Assert.Equal("失血过多未获救治", SurvivalReport.GetDeathCauseLabel(patientA.CauseOfDeath));
        Assert.True(patientB.IsAlive);
    }

    [Fact]
    public void ShareFood_EnforcesSelfPreservationFirst_ThenHelpsHungryPeerWhenSurplusAvailable()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 921, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var hungry = engine.Agents[0];
        var poorPeer = engine.Agents[1];
        var surplusPeer = engine.Agents[2];

        hungry.SuppliesDays = 0.30f;
        poorPeer.SuppliesDays = 1.10f; // 自身也不宽裕 -> 严格遵守第一原则不把自己饿死！
        surplusPeer.SuppliesDays = 3.20f;

        Assert.False(engine.ApplyNpcAidAction(poorPeer, new NpcAidOrder("share_food", hungry.Id, "尝试分粮")));
        Assert.Equal(0.30f, hungry.SuppliesDays, precision: 2);

        Assert.True(engine.ApplyNpcAidAction(surplusPeer, new NpcAidOrder("share_food", hungry.Id, "分你一天口粮")));
        Assert.True(hungry.SuppliesDays >= 1.1f);
        Assert.True(surplusPeer.SuppliesDays >= 1.5f); // 施救者自己仍保有安全底线口粮
        Assert.Contains(engine.RecentWorldEvents, e => e.Text.Contains("分粮互助"));
    }

    [Fact]
    public void TrappedAndShockFrozen_ImmobilizeNpc_UntilRescuedOrCalmedByPeer()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 922, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var trapped = engine.Agents[0];
        var frozen = engine.Agents[1];
        var rescuer = engine.Agents[2];

        trapped.VehicleId = null;
        trapped.CurrentAction = ActionType.Evacuate;
        float startX = trapped.X, startZ = trapped.Z;
        engine.InflictTrapped(trapped, "垮塌石块压住双腿");

        frozen.IsShockFrozen = true;
        frozen.ShockFrozenTimerSec = 15f;
        frozen.Panic = 0.95f;

        engine.Step(0.5f, simHoursPerSec: 0.05f);
        Assert.Equal(startX, trapped.X, precision: 1); // 被困无法自主逃脱

        Assert.True(engine.ApplyNpcAidAction(rescuer, new NpcAidOrder("rescue", trapped.Id, "拉出废墟")));
        Assert.False(trapped.IsTrapped);

        Assert.True(engine.ApplyNpcAidAction(rescuer, new NpcAidOrder("calm", frozen.Id, "深呼吸稳住心神")));
        Assert.False(frozen.IsShockFrozen);
        Assert.True(frozen.Panic < 0.70f);
        Assert.Equal(2, rescuer.TimesHelpedOthers);
    }

    [Fact]
    public async Task LLMScheduler_InjectsAfflictionsAndNearbyDistress_AndParsesAidActionAndBegHelp()
    {
        string reply = "{\"id\":0,\"monologue\":\"我自己余粮充足且健康,赶紧帮1号止血\",\"speech\":\"坚持住我来帮你包扎！\",\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"sticker\":\"medic_heart\",\"aidAction\":{\"type\":\"heal\",\"targetId\":1,\"note\":\"止血包扎\"}}";
        var handler = new AidStreamHandler(reply);
        using var client = new DualTrackLLMClient(messageHandler: handler);
        using var scheduler = new LLMScheduler(client, new TriggerGateOptions { MinBatchSize = 1, MaxBatchSize = 1, MaxInFlightRequests = 1 })
        {
            Mode = LLMRunMode.LocalOllama,
            UseStreamingSingleMode = true
        };

        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 923, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        scheduler.ResetForNewSimulation(engine);

        var helper = engine.Agents[0];
        var injured = engine.Agents[1];
        helper.Health = 1.0f; helper.SuppliesDays = 4.0f;
        injured.X = helper.X + 8f; injured.Z = helper.Z + 6f;
        injured.Health = 0.45f;
        engine.InflictBleeding(injured, 0.75f, "摔伤流血");

        scheduler.RequestPlayerFocusedNpc(helper.Id, "测试主动急救", forceBypassCooldown: true);
        int before = helper.AiDecisionCount;
        for (int i = 0; i < 40 && helper.AiDecisionCount == before; i++)
        {
            scheduler.Tick(engine, "城市特大火灾", 0.05f);
            await Task.Delay(15);
        }

        Assert.Contains("nearbyDistress", handler.LastUserText);
        Assert.Contains("流血掉血", handler.LastUserText);
        Assert.False(injured.IsBleeding);
        Assert.True(helper.TimesHelpedOthers >= 1);
        Assert.True(engine.MutualAidSavesThisRun >= 1);
    }
}
