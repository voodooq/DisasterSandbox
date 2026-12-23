using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class LLMBridgeTests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public List<string> CapturedUrls { get; } = new();
        public List<string?> CapturedAuthHeaders { get; } = new();
        public List<string> CapturedBodies { get; } = new();

        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            CapturedAuthHeaders.Add(request.Headers.Authorization?.ToString());
            if (request.Content != null)
                CapturedBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));

            return await _responder(request, cancellationToken);
        }
    }

    private static List<NPCAgent> MakeBatch(int count)
    {
        var list = new List<NPCAgent>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(new NPCAgent
            {
                Id = i,
                Name = $"NPC-{i:D4}",
                Role = i == 0 ? AgentRole.CommunityLeader : AgentRole.Civilian,
                Panic = 0.45f,
                DisasterConfidence = 0.62f,
                Traits = new AgentTraits { RiskAversion = 0.7f, Altruism = 0.8f, Skepticism = 0.2f }
            });
        }
        return list;
    }

    [Fact]
    public void TriggerGate_RespectsPriorityUpgrade_Batching_Cooldown_And_RateLimit()
    {
        var gate = new TriggerGate(new TriggerGateOptions
        {
            MinBatchSize = 4,
            MaxBatchSize = 6,
            MaxBatchWaitSeconds = 1.5,
            MaxInFlightRequests = 1,
            MaxRequestsPerSecond = 1,
            CooldownP0Seconds = 6.0,
            CooldownP1Seconds = 20.0,
            CooldownP2Seconds = 35.0
        });

        var batch = new List<TriggerRequest>();

        // 仅入队 2 名 P2 市民，未满 4 人且未超时，应等待凑批不发车
        Assert.True(gate.Enqueue(10, TriggerPriority.P2_EventCitizen, "信念跃迁", nowSec: 0.0));
        Assert.True(gate.Enqueue(11, TriggerPriority.P2_EventCitizen, "信念跃迁", nowSec: 0.1));
        Assert.False(gate.TryDequeueBatch(nowSec: 0.2, batch));

        // 玩家点击 NPC 11 -> 自动从 P2 升权为 P0（不重复），且立刻触发发车
        Assert.True(gate.Enqueue(11, TriggerPriority.P0_PlayerSelected, "玩家点击", nowSec: 0.3));
        Assert.Equal(2, gate.PendingCount);
        Assert.True(gate.TryDequeueBatch(nowSec: 0.3, batch));
        Assert.Equal(2, batch.Count);
        Assert.Equal(11, batch[0].NpcId);
        Assert.Equal(TriggerPriority.P0_PlayerSelected, batch[0].Priority);
        Assert.Equal(1, gate.InFlightCount);

        // 冷却校验：NPC 10 处于 P2 35s 冷却期内，普通 P2 入队被拦截
        Assert.False(gate.Enqueue(10, TriggerPriority.P2_EventCitizen, "重复事件", nowSec: 10.0));

        // 并发上限校验（MaxInFlightRequests = 1）：在途未完成时禁止发出第二批
        for (int i = 20; i < 25; i++)
            gate.Enqueue(i, TriggerPriority.P1_KeyRole, "领袖发言", nowSec: 0.4);
        Assert.False(gate.TryDequeueBatch(nowSec: 0.5, batch));

        // 完成后但仍在同一 1 秒窗口内（MaxRequestsPerSecond = 1），应继续被速率限流拦截
        gate.NotifyRequestCompleted();
        Assert.False(gate.TryDequeueBatch(nowSec: 0.8, batch));

        // 超过 1 秒滑动窗口后顺利放行，且批量上限不超过 6 人
        Assert.True(gate.TryDequeueBatch(nowSec: 1.4, batch));
        Assert.Equal(5, batch.Count);
    }

    [Fact]
    public async Task DualTrackLLMClient_ParsesBatchJsonWithMarkdownFenceAndClampsBiases()
    {
        var innerJson = """
        ```json
        {
          "decisions": [
            {"id":0,"goalTag":"疏散社区","speech":"大家跟我往北山走！","monologue":"必须稳住街坊情绪","broadcastConfidence":0.92,"evacuateBias":2.5,"helpBias":0.35,"lootBias":-0.1},
            {"id":1,"goalTag":"囤货","speech":"先去超市抢水！","monologue":"家里干粮不够了","broadcastConfidence":0.6,"hoardBias":0.42},
            {"id":2,"goalTag":"固守","speech":"关紧门窗别出门！","monologue":"外面车太多会堵死","fortifyBias":0.38},
            {"id":3,"goalTag":"观望","speech":"肯定是假新闻","monologue":"不想白跑一趟","evacuateBias":-0.4}
          ]
        }
        ```
        """;

        var openAiResponse = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { message = new { content = innerJson } }
            }
        });

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(openAiResponse, Encoding.UTF8, "application/json")
        }));

        using var client = new DualTrackLLMClient(
            local: new LLMTrackEndpoint { BaseUrl = "http://localhost:11434/v1", Model = "qwen2.5:3b" },
            messageHandler: handler);

        var directives = await client.DecideBatchAsync(MakeBatch(4), "城市特大火灾", 12.0f, LLMTrack.LocalHighFreq);

        Assert.Equal(4, directives.Count);
        Assert.Equal("大家跟我往北山走！", directives[0].SpeechBubble);
        Assert.Equal("必须稳住街坊情绪", directives[0].InnerMonologue);
        Assert.Equal(0.60f, directives[0].ActionBiases[ActionType.Evacuate], precision: 3); // 超界 2.5 被安全钳位至 0.60
        Assert.Equal(0.35f, directives[0].ActionBiases[ActionType.HelpOthers], precision: 3);
        Assert.Equal(0.92f, directives[0].BroadcastConfidence, precision: 3);
        Assert.Equal(0.42f, directives[1].ActionBiases[ActionType.HoardSupplies], precision: 3);
        Assert.Equal(1, client.SucceededRequests);
    }

    [Fact]
    public async Task DualTrackLLMClient_TimeoutCircuitBreaker_ReturnsEmptySilently()
    {
        // 模拟服务端卡顿 5 秒，验证客户端在超时阈值处精准熔断且绝不抛异常
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            await Task.Delay(5000, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = new DualTrackLLMClient(
            local: new LLMTrackEndpoint
            {
                BaseUrl = "http://localhost:11434/v1",
                Model = "qwen2.5:3b",
                Timeout = TimeSpan.FromMilliseconds(220)
            },
            messageHandler: handler);

        var sw = Stopwatch.StartNew();
        var directives = await client.DecideBatchAsync(MakeBatch(4), "未知致命瘟疫", 8.0f, LLMTrack.LocalHighFreq);
        sw.Stop();

        Assert.Empty(directives);
        Assert.Equal(1, client.TimedOutRequests);
        Assert.True(sw.ElapsedMilliseconds < 1200, $"熔断耗时异常过长: {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task DualTrackLLMClient_Http500AndMalformedJson_DegradeGracefully()
    {
        var handler500 = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using var client1 = new DualTrackLLMClient(messageHandler: handler500);
        var res1 = await client1.DecideBatchAsync(MakeBatch(2), "僵尸潮爆发", 4f);
        Assert.Empty(res1);
        Assert.Equal(1, client1.FailedRequests);

        var handlerBadJson = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("NOT_VALID_JSON_AT_ALL", Encoding.UTF8, "application/json")
        }));
        using var client2 = new DualTrackLLMClient(messageHandler: handlerBadJson);
        var res2 = await client2.DecideBatchAsync(MakeBatch(2), "僵尸潮爆发", 4f);
        Assert.Empty(res2);
        Assert.Equal(1, client2.FailedRequests);
    }

    [Fact]
    public async Task DualTrackLLMClient_RoutesBetweenLocalAndCloudTracks()
    {
        var validResp = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = "{\"decisions\":[{\"id\":0,\"speech\":\"ok\",\"monologue\":\"ok\"}]}" } } }
        });

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(validResp, Encoding.UTF8, "application/json")
        }));

        using var client = new DualTrackLLMClient(
            local: new LLMTrackEndpoint { BaseUrl = "http://localhost:11434/v1", ApiKey = "ollama", Model = "qwen2.5:3b" },
            cloud: new LLMTrackEndpoint { BaseUrl = "https://mock.cloud.api/v1", ApiKey = "test-key-xyz", Model = "deepseek-chat" },
            messageHandler: handler);

        await client.DecideBatchAsync(MakeBatch(1), "火灾", 1f, LLMTrack.LocalHighFreq);
        await client.DecideBatchAsync(MakeBatch(1), "火灾", 2f, LLMTrack.CloudHighQuality);

        Assert.Equal(2, handler.CapturedUrls.Count);
        Assert.Equal("http://localhost:11434/v1/chat/completions", handler.CapturedUrls[0]);
        Assert.Equal("https://mock.cloud.api/v1/chat/completions", handler.CapturedUrls[1]);
        Assert.Equal("Bearer test-key-xyz", handler.CapturedAuthHeaders[1]);
        Assert.Contains("qwen2.5:3b", handler.CapturedBodies[0]);
        Assert.Contains("deepseek-chat", handler.CapturedBodies[1]);
    }

    [Fact]
    public async Task LLMScheduler_LeaderSpeechPropagatesBeliefToNearbyCitizens()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 101);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 让 NPC 0 (社区领袖) 旁边站着 NPC 10，把 NPC 11 放到 250m 外
        var leader = engine.Agents[0];
        var nearCitizen = engine.Agents[10];
        var farCitizen = engine.Agents[11];

        nearCitizen.X = leader.X + 12f;
        nearCitizen.Z = leader.Z + 8f;
        nearCitizen.DisasterConfidence = 0.10f;
        nearCitizen.Traits.Skepticism = 0.10f;
        nearCitizen.Traits.Conformity = 0.80f;

        farCitizen.X = leader.X + 250f;
        farCitizen.Z = leader.Z + 250f;
        farCitizen.DisasterConfidence = 0.10f;

        var mockResp = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        content = "{\"decisions\":[{\"id\":0,\"speech\":\"大家赶紧往北撤离！\",\"monologue\":\"形势严峻\",\"broadcastConfidence\":0.95,\"evacuateBias\":0.4}]}"
                    }
                }
            }
        });

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(mockResp, Encoding.UTF8, "application/json")
        }));

        using var client = new DualTrackLLMClient(messageHandler: handler);
        using var scheduler = new LLMScheduler(client);
        scheduler.Mode = LLMRunMode.LocalOllama;
        scheduler.ResetForNewSimulation(engine);

        SpeechEventArgs? receivedSpeech = null;
        scheduler.OnSpeechGenerated += evt => receivedSpeech = evt;

        // P0 点选社区领袖并推进调度器
        Assert.True(scheduler.RequestPlayerFocusedNpc(leader.Id, "玩家聚焦领袖", forceBypassCooldown: true));
        scheduler.Tick(engine, "城市特大火灾", 0.1f);

        // 等待后台异步任务完成并在主线程回收
        for (int wait = 0; wait < 20 && receivedSpeech == null; wait++)
        {
            await Task.Delay(25);
            scheduler.Tick(engine, "城市特大火灾", 0.05f);
        }

        Assert.NotNull(receivedSpeech);
        Assert.Equal("大家赶紧往北撤离！", receivedSpeech!.SpeechBubble);
        Assert.NotNull(leader.ActiveDirective);
        Assert.True(nearCitizen.DisasterConfidence > 0.35f, "45m 内市民应受到社区领袖喊话显著拉动信念");
        Assert.Equal(0.10f, farCitizen.DisasterConfidence, precision: 3);
    }
}
