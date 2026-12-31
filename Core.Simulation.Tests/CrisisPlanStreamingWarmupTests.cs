using System.Net;
using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Crises;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 开局 2/3 危机线索蓝图流式生成、实时字符进度回调、并行起跑上限与静态 Prompt 锁定回归测试。
/// </summary>
public sealed class CrisisPlanStreamingWarmupTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public async Task GenerateCrisisPlanAsync_StreamsSseWithProgressAndStripsThinking()
    {
        string planJson = "{\"title\":\"极寒管网冻裂源\",\"secretRootCause\":\"北站主热交换阀失压\",\"steps\":[{\"stepIndex\":1,\"goalTitle\":\"排查主阀结冰\",\"secretMethod\":\"核查北站热力表压\",\"suggestedJobs\":\"结构工程师\",\"venue\":\"any\",\"needCollab\":false,\"needTool\":false,\"needDiplomacy\":false,\"unlockClue\":\"发现旁通阀异常\"},{\"stepIndex\":2,\"goalTitle\":\"配制防冻介质\",\"secretMethod\":\"协同准备导热防冻液\",\"suggestedJobs\":\"医生\",\"venue\":\"hospital\",\"needCollab\":true,\"needTool\":true,\"needDiplomacy\":false,\"unlockClue\":\"介质就绪\"},{\"stepIndex\":3,\"goalTitle\":\"全城合闸泄压\",\"secretMethod\":\"由领袖统筹开启旁通阀\",\"suggestedJobs\":\"交警队长\",\"venue\":\"center\",\"needCollab\":true,\"needTool\":false,\"needDiplomacy\":true,\"unlockClue\":\"管网恢复正常\"}],\"initialClues\":[{\"jobKeyword\":\"工程\",\"clue\":\"凌晨压力骤降\",\"isNoise\":false}]}";
        string fullPayload = $"<think>先分析居民职业和极寒机制</think>\n{planJson}";

        var handler = new FakeSseCrisisPlanHandler(fullPayload);
        var client = new DualTrackLLMClient(
            local: new LLMTrackEndpoint { BaseUrl = "http://mock-local/v1", Model = "mock-model", Timeout = TimeSpan.FromSeconds(10) },
            cloud: new LLMTrackEndpoint { BaseUrl = "http://mock-cloud/v1", ApiKey = "k1", Model = "nemotron-3.5-super-vl-120b-a12b", Timeout = TimeSpan.FromSeconds(10) },
            messageHandler: handler);

        var progressHistory = new List<int>();
        var plan = await client.GenerateCrisisPlanAsync(
            disasterName: "极寒冰封末日",
            availableOccupations: new[] { "结构工程师", "医生", "交警队长" },
            seed: 9101,
            track: LLMTrack.LocalHighFreq,
            externalCt: CancellationToken.None,
            disasterDetail: "极寒降温",
            difficultySpec: CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier1_LocalAnomaly),
            residentProfileSummary: "总24人",
            onStreamCharProgress: chars => progressHistory.Add(chars));

        Assert.True(handler.CapturedRequestContainsStreamTrue, "请求体必须包含 stream:true");
        Assert.NotNull(plan);
        Assert.Equal("极寒管网冻裂源", plan!.Title);
        Assert.NotEmpty(progressHistory);
        Assert.True(progressHistory[^1] >= 100, $"流式接收回调应上报完整字符数，实际末值={progressHistory[^1]}");
        for (int i = 1; i < progressHistory.Count; i++)
            Assert.True(progressHistory[i] >= progressHistory[i - 1], "流式字符进度应单调不减");
    }

    [Fact]
    public void ParallelWarmupCap_AndStaticPromptSha256_AreLocked()
    {
        Assert.Equal(3, LLMScheduler.MaxParallelAwakenDuringCrisisPlan);
        string actualSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt)));
        Assert.Equal(LockedStaticPromptSha256, actualSha);
    }

    private sealed class FakeSseCrisisPlanHandler : HttpMessageHandler
    {
        private readonly string _content;
        public bool CapturedRequestContainsStreamTrue { get; private set; }

        public FakeSseCrisisPlanHandler(string content)
        {
            _content = content;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            CapturedRequestContainsStreamTrue = body.Contains("\"stream\":true", StringComparison.Ordinal);

            var sse = new StringBuilder();
            const int chunkSize = 20;
            for (int i = 0; i < _content.Length; i += chunkSize)
            {
                string part = _content.Substring(i, Math.Min(chunkSize, _content.Length - i));
                string escaped = part.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
                sse.Append("data: {\"choices\":[{\"delta\":{\"content\":\"").Append(escaped).Append("\"}}]}\n\n");
            }
            sse.Append("data: [DONE]\n\n");

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse.ToString(), Encoding.UTF8, "text/event-stream")
            };
            return resp;
        }
    }
}
