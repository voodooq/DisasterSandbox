using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// P1 NVIDIA NIM 多 Key 轮询、RPM 令牌桶、429/503/超时无感切换重试、
/// 401/403 十分钟隔离、混合思考 &lt;think&gt;/reasoning_content 剥离、多模型池热备切换与 Key 脱敏专项测试。
/// </summary>
public sealed class CloudKeyFailoverTests
{
    private sealed class StubCloudHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, int, HttpResponseMessage> _responder;
        public List<(string AuthHeader, string Body)> Calls { get; } = new();

        public StubCloudHandler(Func<HttpRequestMessage, string, int, HttpResponseMessage> responder)
            => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            string auth = request.Headers.Authorization?.Parameter ?? string.Empty;
            int idx;
            lock (Calls)
            {
                idx = Calls.Count;
                Calls.Add((auth, body));
            }
            return _responder(request, body, idx);
        }
    }

    private static HttpResponseMessage BuildSseOk(params string[] contentChunks)
    {
        var sb = new StringBuilder();
        foreach (string c in contentChunks)
        {
            string line = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = c } } } });
            sb.Append("data: ").AppendLine(line).AppendLine();
        }
        sb.AppendLine("data: [DONE]");
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sb.ToString(), Encoding.UTF8)
        };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return resp;
    }

    private static HttpResponseMessage Build429(int retryAfterSec = 25)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{\"error\":\"rate_limited\"}", Encoding.UTF8, "application/json")
        };
        resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSec));
        return resp;
    }

    private const string ValidNpcJson =
        "{\"id\":0,\"monologue\":\"先核对线索\",\"speech\":\"@老周 快去北山汇合！\",\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"sticker\":\"craft_idea\",\"movePlan\":{\"mode\":\"hold\",\"reason\":\"核对\"}}";

    [Fact]
    public void KeyRing_RoundRobin_AndPerKeyNvidia32RpmTokenBucket()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var ring = new CloudApiKeyRing(
            "https://integrate.api.nvidia.com/v1",
            new[] { "nvapi-secret-alpha-1111", "nvapi-secret-beta-2222" },
            new[] { "qwen/qwen2.5-72b-instruct" },
            utcNowProvider: () => now);

        Assert.Equal(2, ring.KeyCount);
        Assert.Equal(32, ring.MaxRpmPerKey);

        var l1 = ring.AcquireNextSlot();
        var l2 = ring.AcquireNextSlot();
        var l3 = ring.AcquireNextSlot();

        Assert.NotNull(l1);
        Assert.NotNull(l2);
        Assert.NotNull(l3);
        Assert.Equal("Key#1", l1!.SlotLabel);
        Assert.Equal("Key#2", l2!.SlotLabel);
        Assert.Equal(TimeSpan.Zero, l1.WaitBeforeSend);
        Assert.Equal(TimeSpan.Zero, l2.WaitBeforeSend);
        // 双 Key 同毫秒轮回至 Key#1 时，应触发 32 RPM 单 Key 令牌桶等待（60/32 = 1.875s）
        Assert.Equal("Key#1", l3!.SlotLabel);
        Assert.InRange(l3.WaitBeforeSend.TotalSeconds, 1.80, 1.95);

        // 严格脱敏校验：绝不泄露任何 Key 明文片段
        string summary = ring.GetSafeStatusSummary();
        Assert.DoesNotContain("nvapi", summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alpha", summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("beta", summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DualKey_On429_CoolsDownFirstKeyUsingRetryAfter_SwitchesTransparently_AndMasksSecrets()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        const string key1 = "nvapi-SUPER-SECRET-KEY-ONE";
        const string key2 = "nvapi-SUPER-SECRET-KEY-TWO";

        var handler = new StubCloudHandler((_, _, idx) =>
            idx == 0 ? Build429(retryAfterSec: 42) : BuildSseOk(ValidNpcJson));

        var cloudEp = new LLMTrackEndpoint
        {
            BaseUrl = "https://integrate.api.nvidia.com/v1",
            ApiKeys = new[] { key1, key2 },
            Model = "qwen/qwen2.5-72b-instruct",
            Timeout = TimeSpan.FromSeconds(5)
        };

        using var client = new DualTrackLLMClient(
            cloud: cloudEp,
            messageHandler: handler,
            cloudUtcNowProvider: () => now,
            delayAsyncProvider: (_, _) => Task.CompletedTask);

        var npc = new NPCAgent { Id = 0, Name = "陈工", Occupation = "电网工程师" };
        var dir = await client.DecideSingleStreamingAsync(
            npc, "测试灾变", 1.0f, LLMTrack.CloudHighQuality,
            new { myPos = new[] { 0, 0 } }, null, null, null, null, null, 27f, 24, 5, null);

        Assert.NotNull(dir);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal(key1, handler.Calls[0].AuthHeader);
        Assert.Equal(key2, handler.Calls[1].AuthHeader);

        // Key#1 应严格按 Retry-After=42s 进入冷却隔离
        Assert.True(client.CloudKeyRing.IsSlotCooling(0));
        Assert.False(client.CloudKeyRing.IsSlotCooling(1));
        Assert.Equal(42.0, (client.CloudKeyRing.GetSlotCooldownUntil(0) - now).TotalSeconds, precision: 1);

        // UI 状态仅显示脱敏槽位切换，严禁包含真实 Key 字符串
        Assert.Contains("Key#1→Key#2", client.LastStatus, StringComparison.Ordinal);
        Assert.DoesNotContain(key1, client.LastStatus, StringComparison.Ordinal);
        Assert.DoesNotContain(key2, client.LastStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("SUPER-SECRET", client.CloudKeyRingSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void KeyRing_On401Or403_QuarantinesSlotForTenMinutes()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var ring = new CloudApiKeyRing(
            "https://integrate.api.nvidia.com/v1",
            new[] { "nvapi-bad", "nvapi-good" },
            new[] { "qwen/qwen2.5-72b-instruct" },
            utcNowProvider: () => now);

        ring.ReportFailure(0, HttpStatusCode.Unauthorized, null, isTimeout: false, out bool rotated);
        Assert.False(rotated);
        Assert.True(ring.IsSlotCooling(0));
        Assert.Equal(600.0, (ring.GetSlotCooldownUntil(0) - now).TotalSeconds, precision: 1);

        // 接下来的获取应跳过坏 Key#1，稳定命中健康 Key#2
        var lease = ring.AcquireNextSlot();
        Assert.NotNull(lease);
        Assert.Equal("Key#2", lease!.SlotLabel);
    }

    [Fact]
    public async Task HybridThinkingModel_StripsReasoningAndCrossChunkThinkTags_AndDowngradesRejectedThinkingParam()
    {
        var handler = new StubCloudHandler((_, body, idx) =>
        {
            if (idx == 0)
            {
                // 首次请求应自动附带 enable_thinking:false；故意返回 400 触发自适应降级去掉该扩展参数
                Assert.Contains("enable_thinking", body, StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"unsupported param\"}", Encoding.UTF8, "application/json")
                };
            }

            // 第 2 次（降级重试）与第 3 次（记忆后直接省参数）均不应再带 enable_thinking
            Assert.DoesNotContain("enable_thinking", body, StringComparison.Ordinal);

            // 返回包含 delta.reasoning_content 和跨 chunk 拆分的 <think>...</think> 推理块
            var sb = new StringBuilder();
            sb.Append("data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"长篇内部思考内容不可进入JSON\"}}]}\n\n");
            sb.Append("data: {\"choices\":[{\"delta\":{\"content\":\"<th\"}}]}\n\n");
            sb.Append("data: {\"choices\":[{\"delta\":{\"content\":\"ink>这是应该剥离的思路</thi\"}}]}\n\n");
            sb.Append("data: {\"choices\":[{\"delta\":{\"content\":\"nk>\"}}]}\n\n");
            string validChunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = ValidNpcJson } } } });
            sb.Append("data: ").AppendLine(validChunk).AppendLine();
            sb.AppendLine("data: [DONE]");
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sb.ToString(), Encoding.UTF8)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return resp;
        });

        var cloudEp = new LLMTrackEndpoint
        {
            BaseUrl = "https://integrate.api.nvidia.com/v1",
            ApiKeys = new[] { "nvapi-k1" },
            Model = "qwen/qwen3-235b-a22b",
            Timeout = TimeSpan.FromSeconds(5)
        };

        using var client = new DualTrackLLMClient(
            cloud: cloudEp,
            messageHandler: handler,
            delayAsyncProvider: (_, _) => Task.CompletedTask);

        var partialSeen = new List<string>();
        var npc = new NPCAgent { Id = 0, Name = "林医生", Occupation = "急诊科医生" };
        var d1 = await client.DecideSingleStreamingAsync(
            npc, "测试灾变", 1.0f, LLMTrack.CloudHighQuality,
            new { myPos = new[] { 0, 0 } }, null, null, null, null, null, 27f, 24, 5, null,
            onStreamPartial: (_, mono, sp) => partialSeen.Add($"{mono}|{sp}"));
        var d2 = await client.DecideSingleStreamingAsync(
            npc, "测试灾变", 1.2f, LLMTrack.CloudHighQuality,
            new { myPos = new[] { 0, 0 } }, null, null, null, null, null, 26.8f, 24, 5, null);

        Assert.NotNull(d1);
        Assert.NotNull(d2);
        Assert.Equal("先核对线索", d1!.InnerMonologue);
        Assert.DoesNotContain(partialSeen, s => s.Contains("剥离", StringComparison.Ordinal) || s.Contains("think", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, handler.Calls.Count); // 第1次400 + 降级第2次成功 + 第3次直接跳过扩展参数
    }

    [Fact]
    public async Task ModelPoolFailover_RotatesToBackupModelOnSustained503_AndRecoversAfter5Minutes()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var handler = new StubCloudHandler((_, body, _) =>
        {
            if (body.Contains("primary-bad-model", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":\"overloaded\"}", Encoding.UTF8, "application/json")
                };
            }
            return BuildSseOk(ValidNpcJson);
        });

        var cloudEp = new LLMTrackEndpoint
        {
            BaseUrl = "https://integrate.api.nvidia.com/v1",
            ApiKeys = new[] { "nvapi-k1", "nvapi-k2" },
            Model = "primary-bad-model",
            FallbackModels = new[] { "meta/llama-3.3-70b-instruct" },
            Timeout = TimeSpan.FromSeconds(5)
        };

        using var client = new DualTrackLLMClient(
            cloud: cloudEp,
            messageHandler: handler,
            cloudUtcNowProvider: () => now,
            delayAsyncProvider: (_, _) => Task.CompletedTask);

        var npc = new NPCAgent { Id = 0, Name = "周警官", Occupation = "交警" };

        // 第 1 次单请求耗尽 2 次失败；第 2 次累计满阈值(3) 自动切至热备 llama-3.3-70b-instruct 并成功！
        await client.DecideSingleStreamingAsync(
            npc, "测试灾变", 1.0f, LLMTrack.CloudHighQuality,
            new { myPos = new[] { 0, 0 } }, null, null, null, null, null, 27f, 24, 5, null);

        now = now.AddSeconds(20);
        var okDir = await client.DecideSingleStreamingAsync(
            npc, "测试灾变", 1.1f, LLMTrack.CloudHighQuality,
            new { myPos = new[] { 0, 0 } }, null, null, null, null, null, 26.9f, 24, 5, null);

        Assert.NotNull(okDir);
        Assert.Equal("meta/llama-3.3-70b-instruct", client.ActiveCloudModel);

        // 5 分钟后再次获取槽位，应平滑切回主力模型探测恢复
        now = now.AddSeconds(305);
        var recoveryLease = client.CloudKeyRing.AcquireNextSlot();
        Assert.NotNull(recoveryLease);
        Assert.Equal("primary-bad-model", recoveryLease!.Model);
    }

    [Fact]
    public void LiveThoughtInterval_TargetsTenToSixteenMinutePreDisasterPacing()
    {
        double interval = LlmRuntimeOptionResolver.ResolveLiveThoughtIntervalSeconds(isLiveMode: true, isCloudMode: true);
        Assert.Equal(5.0, interval);

        double mins24 = LlmRuntimeOptionResolver.ComputeEstimatedPreDisasterMinutes(24, interval);
        double mins50 = LlmRuntimeOptionResolver.ComputeEstimatedPreDisasterMinutes(50, interval);
        Assert.InRange(mins24, 10.0, 16.0);
        // 方案 2 平衡档将 50 人群像预算由 150 提升至 220，5.0s 默认节拍下灾前约 18.3 分钟
        Assert.InRange(mins50, 12.0, 20.0);

        Assert.Equal(0.0, LlmRuntimeOptionResolver.ResolveLiveThoughtIntervalSeconds(isLiveMode: false, isCloudMode: false));
        Assert.Equal(7.5, LlmRuntimeOptionResolver.ResolveLiveThoughtIntervalSeconds(isLiveMode: true, isCloudMode: true, envOverride: "7.5"));
    }

    [Fact]
    public void BuildFromEnvironment_WithOnlyPluralCloudApiKeys_ListsNvidiaNimModels()
    {
        var presets = LlmRuntimeOptionResolver.BuildFromEnvironment(
            localBaseUrl: null,
            localModel: null,
            cloudApiKey: null,
            geminiApiKey: null,
            cloudBaseUrl: "https://integrate.api.nvidia.com/v1",
            cloudModel: "meta/llama-3.3-70b-instruct",
            cloudModelsCsv: "meta/llama-3.3-70b-instruct,qwen/qwen2.5-72b-instruct",
            cloudApiKeysCsv: "nvapi-a,nvapi-b");

        Assert.Contains(presets, p => p.Mode == LLMRunMode.CloudApi && p.DisplayLabel.StartsWith("云端 NIM (", StringComparison.Ordinal));
        Assert.Equal(2, presets.Count(p => p.Mode == LLMRunMode.CloudApi));
    }
}
