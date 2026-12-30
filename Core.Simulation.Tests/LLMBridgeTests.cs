using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Crises;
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

    [Fact]
    public async Task DualTrackLLMClient_InjectsTraitsAndKolSlots_IntoRequestPayload()
    {
        var validResp = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = "{\"decisions\":[{\"id\":0,\"chosenAction\":\"HoardSupplies\",\"targetIntent\":\"rally_crowd\",\"followKolId\":-1,\"speech\":\"ok\",\"monologue\":\"ok\"}]}" } } }
        });

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(validResp, Encoding.UTF8, "application/json")
        }));

        var skeptic = new NPCAgent
        {
            Id = 0,
            Name = "陈锐",
            Occupation = "自媒体博主",
            Traits = new AgentTraits { Skepticism = 0.85f, Altruism = 0.20f, Conformity = 0.15f, RiskAversion = 0.25f }
        };

        using var client = new DualTrackLLMClient(messageHandler: handler);
        await client.DecideBatchAsync(
            new[] { skeptic },
            "僵尸潮爆发",
            currentSimHour: 3.0f,
            LLMTrack.LocalHighFreq,
            activeKolIntel: new object[] { new { id = 9, name = "任星河", doctrine = "小区自救公约" } },
            maxKols: 5);

        Assert.Single(handler.CapturedBodies);
        using var outer = JsonDocument.Parse(handler.CapturedBodies[0]);
        string userPrompt = outer.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
        Assert.Contains("\"maxKols\":5", userPrompt);
        Assert.Contains("\"kolSlotsLeft\":4", userPrompt);
        Assert.Contains("怀疑权威", userPrompt);
        Assert.Contains("极度利己", userPrompt);
        Assert.DoesNotContain("\\u", userPrompt); // 确认原生中文直出，零 \uXXXX 膨胀！
    }

    [Fact]
    public async Task LLMScheduler_PureAiMode_AlignsAffirmativeReply_AndRespectsExplicitReject()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 202, maxKols: 5);
        var engine = new SimulationEngine(cfg, new ZombieDisasterModule());

        // NPC 0 先通过 AI 自主崛起为 KOL
        Assert.True(engine.Kols.TryPromoteByAiWill(
            engine.Agents[0], "小区自救公约", "业委会统一囤货互保！", null, engine.Agents, 1.0f, engine.Grid));

        // NPC 1 明确 @回复 支持但漏填 followKolId (应语义对齐入伙)
        // NPC 2 明确 @回复 但显式填 followKolId = -1 (应严格尊重保持独立)
        // NPC 3 明确 @回复 且说出反对词且漏填 followKolId (绝不能强行拉入)
        var mockResp = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        content = """
                        {"decisions":[
                          {"id":1,"chosenAction":"HelpOthers","targetIntent":"follow_kol","replyToId":0,"sticker":"car_go","speech":"任主任，我开车能跑运输！","monologue":"跟着团队更安全"},
                          {"id":2,"chosenAction":"HoardSupplies","targetIntent":"supermarket","followKolId":-1,"replyToId":0,"sticker":"skeptic_eye","speech":"任主任加油，我先自己囤粮！","monologue":"暂不站队"},
                          {"id":3,"chosenAction":"LiveNormally","targetIntent":"roam","replyToId":0,"sticker":"angry_fight","speech":"别忽悠了，我不信你那套！","monologue":"全是制造恐慌"}
                        ]}
                        """
                    }
                }
            }
        });

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(mockResp, Encoding.UTF8, "application/json")
        }));

        using var client = new DualTrackLLMClient(messageHandler: handler);
        using var scheduler = new LLMScheduler(client, new TriggerGateOptions { MinBatchSize = 3, MaxBatchSize = 3, MaxInFlightRequests = 1 });
        scheduler.Mode = LLMRunMode.LocalOllama;
        scheduler.ResetForNewSimulation(engine);

        scheduler.RequestPlayerFocusedNpc(1, "测试响应入伙", forceBypassCooldown: true);
        scheduler.RequestPlayerFocusedNpc(2, "测试显式独立", forceBypassCooldown: true);
        scheduler.RequestPlayerFocusedNpc(3, "测试反对回复", forceBypassCooldown: true);
        scheduler.Tick(engine, "僵尸潮爆发", 0.1f);

        for (int w = 0; w < 20 && engine.Agents[1].AiDecisionCount == 0; w++)
        {
            await Task.Delay(25);
            scheduler.Tick(engine, "僵尸潮爆发", 0.05f);
        }

        Assert.Equal(0, engine.Agents[1].FollowingKolId);
        Assert.Null(engine.Agents[2].FollowingKolId);
        Assert.Null(engine.Agents[3].FollowingKolId);
        Assert.Equal(1, engine.Agents[0].FollowerCount);
    }

    [Fact]
    public async Task LLMScheduler_PureAiMode_MultiKolRivalry_TriggersDiplomacyAndAudienceQueue()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 303, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 第 1 批：NPC 0 与 NPC 1 各自通过 AI 自主崛起创立对立派系，NPC 2 站队 NPC 0
        int callCount = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            callCount++;
            string inner = callCount == 1
                ? """
                  {"decisions":[
                    {"id":0,"chosenAction":"HelpOthers","targetIntent":"rally_crowd","followKolId":-1,"becomeKol":true,"doctrineName":"北撤互助盟","manifesto":"趁早沿主干道撤往北山!","sticker":"salute_rally","speech":"大家跟我往北撤!","monologue":"先拉人"},
                    {"id":1,"chosenAction":"HoardSupplies","targetIntent":"rally_crowd","followKolId":-1,"becomeKol":true,"doctrineName":"铁壁囤粮帮","manifesto":"别去送死，跟我抢粮固守!","sticker":"angry_fight","speech":"跟我囤粮建堡垒!","monologue":"争夺话语权"}
                  ]}
                  """
                : """
                  {"decisions":[
                    {"id":1,"chosenAction":"LootSupplies","targetIntent":"supermarket","followKolId":-1,"diplomacy":{"action":"steal_supplies","targetId":0,"reason":"削弱撤离派粮仓"},"sticker":"knife_betray","speech":"趁乱把北撤盟的公粮端了!","monologue":"活到最后才算赢"},
                    {"id":2,"chosenAction":"HelpOthers","targetIntent":"follow_kol","followKolId":0,"sticker":"salute_rally","speech":"我加入北撤互助盟!","monologue":"跟着靠谱领袖"}
                  ]}
                  """;

            string resp = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = inner } } } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(resp, Encoding.UTF8, "application/json")
            });
        });

        using var client = new DualTrackLLMClient(messageHandler: handler);
        using var scheduler = new LLMScheduler(client, new TriggerGateOptions { MinBatchSize = 2, MaxBatchSize = 2, MaxInFlightRequests = 1 });
        scheduler.Mode = LLMRunMode.LocalOllama;
        scheduler.ResetForNewSimulation(engine);

        scheduler.RequestPlayerFocusedNpc(0, "派系1", forceBypassCooldown: true);
        scheduler.RequestPlayerFocusedNpc(1, "派系2", forceBypassCooldown: true);
        scheduler.Tick(engine, "城市特大火灾", 0.1f);

        for (int w = 0; w < 20 && !engine.Agents[1].IsKol; w++)
        {
            await Task.Delay(25);
            scheduler.Tick(engine, "城市特大火灾", 0.05f);
        }

        Assert.True(engine.Agents[0].IsKol);
        Assert.True(engine.Agents[1].IsKol);
        Assert.True(scheduler.Gate.PendingCount > 0, "新 KOL 崛起后应立刻唤醒周边未站队听众进入队列");

        // 清空队列后专门派发第 2 批：KOL 1 暗算劫粮 KOL 0 + 市民 2 站队 KOL 0
        scheduler.Gate.Reset();
        scheduler.RequestPlayerFocusedNpc(1, "发动外交暗算", forceBypassCooldown: true);
        scheduler.RequestPlayerFocusedNpc(2, "市民站队", forceBypassCooldown: true);
        scheduler.Tick(engine, "城市特大火灾", 0.1f);

        for (int w = 0; w < 20 && engine.Kols.TotalSabotagesExecuted == 0; w++)
        {
            await Task.Delay(25);
            scheduler.Tick(engine, "城市特大火灾", 0.05f);
        }

        Assert.True(engine.Kols.TotalSabotagesExecuted >= 1);
        Assert.True(engine.Agents[1].SabotageCount >= 1);
        Assert.True(engine.Agents[0].BetrayedCount >= 1);
        Assert.Equal(0, engine.Agents[2].FollowingKolId);
        Assert.Equal(1, engine.Agents[0].FollowerCount);
    }

    [Fact]
    public void LlmRuntimeOptionResolver_MatchesBatEnvironment_AndComputesAdaptivePreloadTargets()
    {
        // 1. 纯本地 AtomicChat .bat（配了 LLM_LOCAL_*，清空了 GEMINI_API_KEY / LLM_CLOUD_API_KEY）：
        //    只列本地模型 + 离线 Mock，绝不列出未配置的 Gemini 模型！
        var localOnly = LlmRuntimeOptionResolver.BuildFromEnvironment(
            localBaseUrl: "http://127.0.0.1:1337/v1",
            localModel: "AtomicChat/Qwen4-35B-A3B-Uncensored-AD-Q4_K_M",
            cloudApiKey: "",
            geminiApiKey: "",
            cloudBaseUrl: null,
            cloudModel: null);
        Assert.Equal(2, localOnly.Count);
        Assert.Equal(LLMRunMode.LocalOllama, localOnly[0].Mode);
        Assert.Contains("Qwen4-35B-A3B", localOnly[0].DisplayLabel);
        Assert.Equal(LLMRunMode.DemoMock, localOnly[1].Mode);
        Assert.DoesNotContain(localOnly, o => o.DisplayLabel.Contains("Gemini", StringComparison.OrdinalIgnoreCase));

        // 2. 纯云端第三方 .bat（如 DeepSeek）：只列实际配置的 deepseek-chat + Mock，不列 Gemini 或未配的本地项
        var customCloud = LlmRuntimeOptionResolver.BuildFromEnvironment(
            localBaseUrl: null,
            localModel: null,
            cloudApiKey: "sk-test-key",
            geminiApiKey: null,
            cloudBaseUrl: "https://api.deepseek.com/v1",
            cloudModel: "deepseek-chat");
        Assert.Equal(2, customCloud.Count);
        Assert.Equal(LLMRunMode.CloudApi, customCloud[0].Mode);
        Assert.Equal("deepseek-chat", customCloud[0].CloudModelOverride);
        Assert.DoesNotContain(customCloud, o => o.DisplayLabel.Contains("Gemini", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(customCloud, o => o.Mode == LLMRunMode.LocalOllama);

        // 3. 纯 Gemini .bat（仅配了 GEMINI_API_KEY）：只列 Gemini 可用项 + Mock，不列未配的本地项
        var geminiOnly = LlmRuntimeOptionResolver.BuildFromEnvironment(
            localBaseUrl: null,
            localModel: null,
            cloudApiKey: null,
            geminiApiKey: "test-gemini-key",
            cloudBaseUrl: null,
            cloudModel: null);
        Assert.Equal(LLMRunMode.CloudApi, geminiOnly[0].Mode);
        Assert.Contains("Gemini", geminiOnly[0].DisplayLabel);
        Assert.DoesNotContain(geminiOnly, o => o.Mode == LLMRunMode.LocalOllama);
        Assert.Equal(LLMRunMode.DemoMock, geminiOnly[^1].Mode);

        // 4. 方案 A 自适应开局 Loading 预热觉醒目标人数校验（本地与在线统一 8 人开局，防止预热冻结期过度推进）
        Assert.Equal(8, LlmRuntimeOptionResolver.GetRecommendedPreloadAwakenTarget(LLMRunMode.LocalOllama, 50));
        Assert.Equal(8, LlmRuntimeOptionResolver.GetRecommendedPreloadAwakenTarget(LLMRunMode.CloudApi, 50));
        Assert.Equal(8, LlmRuntimeOptionResolver.GetRecommendedPreloadAwakenTarget(LLMRunMode.CloudApi, 24));
        Assert.Equal(0, LlmRuntimeOptionResolver.GetRecommendedPreloadAwakenTarget(LLMRunMode.DemoMock, 50));
        Assert.Equal(5, LlmRuntimeOptionResolver.GetRecommendedPreloadAwakenTarget(LLMRunMode.LocalOllama, 5));

        // 5. 在线高速 API vs 本地慢速大模型自适应时钟流速校验：拉平每模拟小时认知思考密度，消除速率分裂！
        float cloudFastHps = LlmRuntimeOptionResolver.ComputeAdaptiveSimHoursPerSec(LLMRunMode.CloudApi, observedLatencySec: 1.3, minRequestIntervalSec: 0.0, populationCount: 24, hasPendingAwakening: true);
        float cloudPaced5sHps = LlmRuntimeOptionResolver.ComputeAdaptiveSimHoursPerSec(LLMRunMode.CloudApi, observedLatencySec: 1.3, minRequestIntervalSec: 5.0, populationCount: 24, hasPendingAwakening: false);
        float localSlowHps = LlmRuntimeOptionResolver.ComputeAdaptiveSimHoursPerSec(LLMRunMode.LocalOllama, observedLatencySec: 10.0, minRequestIntervalSec: 0.0, populationCount: 24, hasPendingAwakening: false);

        // 云端不限速时模拟时钟自然提速，避免白嫖 8 倍思考次数；每模拟小时思考次数均收敛在合理区间
        Assert.True(cloudFastHps > cloudPaced5sHps * 2.5f, $"云端不限速时钟({cloudFastHps:F4}h/s)应显著快于5s节拍({cloudPaced5sHps:F4}h/s)以维持恒定思考密度");
        Assert.True(cloudPaced5sHps > localSlowHps, $"5s节拍云端时钟({cloudPaced5sHps:F4}h/s)应快于10s本地模型({localSlowHps:F4}h/s)");
        double cloudFastThoughtsPerHour = (1.0 / cloudFastHps) / 1.3;
        double cloud5sThoughtsPerHour = (1.0 / cloudPaced5sHps) / 5.0;
        Assert.InRange(cloudFastThoughtsPerHour, 6.0, 9.5);
        Assert.InRange(cloud5sThoughtsPerHour, 7.0, 9.0);
    }

    [Fact]
    public void CluePriorityAwakeningOrder_PrioritizesUsefulRealClueHoldersBeforeNoiseAndPlainCitizens()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 2026, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 24 人默认小镇职业结构均衡验证：不再前 10 人全是社区领袖，医生/警员/工程师各有代表
        Assert.InRange(engine.Agents.Count(a => a.Role == AgentRole.CommunityLeader), 3, 6);
        Assert.True(engine.Agents.Count(a => a.Role == AgentRole.Doctor) >= 2);
        Assert.True(engine.Agents.Count(a => a.Role == AgentRole.Police) >= 2);
        Assert.True(engine.Agents.Count(a => a.Role == AgentRole.Engineer) >= 2);

        // 构造带「真实有效线索 + 待证伪噪点线索」的危机蓝图，通过 InstallCrisisPlan 端到端校验觉醒优先级顺序
        var doctor = engine.Agents.First(a => a.Role == AgentRole.Doctor);
        var plainCitizen = engine.Agents.First(a => a.Role == AgentRole.Civilian);
        var noiseHolder = engine.Agents.Last(a => a.Role == AgentRole.Civilian && a.Id != plainCitizen.Id);

        string realDoctorClue = "急诊科连续收治三名吸入同种蓝灰微尘的患者，指向西区地下泄压阀。";
        string realCivilianClue = "老街区排水井盖昨晚喷出带金属腥味的冷雾。";
        string noiseClue = "有传言说是附近烤肉店油烟排风口堵塞引起异味。";

        var plan = new CrisisSolutionPlan
        {
            Title = "地脉有毒气溶胶泄露",
            DifficultySpec = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier1_LocalAnomaly),
            Steps =
            {
                new CrisisStep
                {
                    StepIndex = 0,
                    GoalTitle = "采集气溶胶样本并定位泄压井",
                    SecretMethodSummary = "医护与工程师核对样本与管网气压",
                    SuggestedProfessions = $"{doctor.Occupation}/工程师",
                    RequiresToolOrResearch = true
                }
            },
            InitialClues =
            {
                new InitialCrisisClue(doctor.Occupation, realDoctorClue, IsNoise: false),
                new InitialCrisisClue(plainCitizen.Occupation, realCivilianClue, IsNoise: false),
                new InitialCrisisClue(noiseHolder.Occupation, noiseClue, IsNoise: true)
            }
        };

        engine.InstallCrisisPlan(plan);
        var actualDocHolder = engine.Agents.First(a => a.KnownClues.Contains(realDoctorClue));
        var actualRealHolder = engine.Agents.First(a => a.KnownClues.Contains(realCivilianClue));
        var actualNoiseHolder = engine.Agents.First(a => a.KnownClues.Contains(noiseClue));
        var bystander = engine.Agents.First(a => a.Role == AgentRole.Civilian && a.KnownClues.Count == 0 && !CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation));

        using var scheduler = new LLMScheduler { Mode = LLMRunMode.DemoMock };
        scheduler.ResetForNewSimulation(engine);
        var order = scheduler.GetAwakeningOrderSnapshot();

        int posDoctor = order.ToList().IndexOf(actualDocHolder.Id);
        int posPlainReal = order.ToList().IndexOf(actualRealHolder.Id);
        int posNoise = order.ToList().IndexOf(actualNoiseHolder.Id);
        int posBystander = order.ToList().IndexOf(bystander.Id);

        // 严格顺序：真线索+对口专业(第1位) < 其他真线索持有者 < 仅持噪点线索者 < 无线索普通市民
        Assert.Equal(0, posDoctor);
        Assert.True(posDoctor < posPlainReal, $"对口真线索专家({posDoctor})应先于其他真线索持有者({posPlainReal})觉醒");
        Assert.True(posPlainReal < posNoise, $"真实有效线索持有者({posPlainReal})应先于噪点干扰线索持有者({posNoise})觉醒");
        Assert.True(posNoise < posBystander, $"持有噪点线索者({posNoise})应先于完全无线索的非专业路人({posBystander})");
    }
}
