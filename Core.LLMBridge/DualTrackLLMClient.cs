using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Core.Simulation.Agents;

namespace Core.LLMBridge;

public enum LLMTrack
{
    LocalHighFreq,    // 本地 Ollama / llama.cpp (默认 qwen2.5:3b，可配 7b 兼顾 8GB 显存)
    CloudHighQuality  // 云端 OpenAI-Compatible API (环境变量配置，如 Gemini / DeepSeek / OpenAI)
}

public sealed class LLMTrackEndpoint
{
    public string BaseUrl { get; init; } = "http://localhost:11434/v1";
    public string ApiKey { get; init; } = "ollama";
    public string Model { get; init; } = "qwen2.5:3b";
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMilliseconds(2500);

    public static LLMTrackEndpoint CreateLocalOllama(string? model = null, string? baseUrl = null, int timeoutMs = 2500) => new()
    {
        BaseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? (Environment.GetEnvironmentVariable("LLM_LOCAL_BASE_URL") ?? "http://localhost:11434/v1")
            : baseUrl,
        ApiKey = "ollama",
        Model = string.IsNullOrWhiteSpace(model)
            ? (Environment.GetEnvironmentVariable("LLM_LOCAL_MODEL") ?? "qwen2.5:3b")
            : model,
        Timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 15000))
    };

    public static LLMTrackEndpoint CreateCloudFromEnvironment(string? modelOverride = null, int timeoutMs = 8000)
    {
        string cloudKey = Environment.GetEnvironmentVariable("LLM_CLOUD_API_KEY")
                          ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                          ?? string.Empty;

        string defaultBase = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"))
            ? "https://generativelanguage.googleapis.com/v1beta/openai"
            : "https://generativelanguage.googleapis.com/v1beta/openai";

        string baseUrl = Environment.GetEnvironmentVariable("LLM_CLOUD_BASE_URL") ?? defaultBase;
        string model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride
            : (Environment.GetEnvironmentVariable("LLM_CLOUD_MODEL") ?? "gemini-3.5-flash-lite");

        return new LLMTrackEndpoint
        {
            BaseUrl = baseUrl,
            ApiKey = cloudKey,
            Model = model,
            Timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 20000))
        };
    }
}

/// <summary>
/// 双轨 OpenAI-Compatible 异步批量决策客户端：
/// - 支持本地 Ollama（默认 http://localhost:11434/v1）与云端 OpenAI 兼容 API 双轨切换；
/// - 将 4~6 名关键 NPC 打包进单次 JSON 请求，强容错解析 actionBiases / speech / monologue；
/// - 严格执行 2.5s 硬超时静默熔断，超时/断网/畸形响应统一返回空字典由 Utility AI 无缝兜底。
/// </summary>
public sealed class DualTrackLLMClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private LLMTrackEndpoint _local;
    private LLMTrackEndpoint _cloud;

    private int _totalRequests;
    private int _succeededRequests;
    private int _timedOutRequests;
    private int _failedRequests;
    private double _lastLatencyMs;
    private string _lastStatus = "就绪";

    public int TotalRequests => Volatile.Read(ref _totalRequests);
    public int SucceededRequests => Volatile.Read(ref _succeededRequests);
    public int TimedOutRequests => Volatile.Read(ref _timedOutRequests);
    public int FailedRequests => Volatile.Read(ref _failedRequests);
    public double LastLatencyMs => Volatile.Read(ref _lastLatencyMs);
    public string LastStatus => Volatile.Read(ref _lastStatus);

    public DualTrackLLMClient(
        LLMTrackEndpoint? local = null,
        LLMTrackEndpoint? cloud = null,
        HttpMessageHandler? messageHandler = null)
    {
        _local = local ?? LLMTrackEndpoint.CreateLocalOllama();
        _cloud = cloud ?? LLMTrackEndpoint.CreateCloudFromEnvironment();

        if (messageHandler != null)
        {
            _http = new HttpClient(messageHandler, disposeHandler: false);
            _ownsHttpClient = true;
        }
        else
        {
            _http = new HttpClient();
            _ownsHttpClient = true;
        }

        // HttpClient 本身不设全局短超时，由每次请求的 CancellationTokenSource 精准执行 2.5s 熔断
        _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public void UpdateEndpoint(LLMTrack track, LLMTrackEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (track == LLMTrack.LocalHighFreq) _local = endpoint;
        else _cloud = endpoint;
    }

    public LLMTrackEndpoint GetEndpoint(LLMTrack track) =>
        track == LLMTrack.LocalHighFreq ? _local : _cloud;

    /// <summary>
    /// 异步批量决策接口：将 1~6 名 NPC 打包进一次请求，超时 2.5s 自动静默熔断返回空字典
    /// </summary>
    public async Task<Dictionary<int, LLMDirective>> DecideBatchAsync(
        IReadOnlyList<NPCAgent> batch,
        string disasterName,
        float currentSimHour,
        LLMTrack track = LLMTrack.LocalHighFreq,
        CancellationToken externalCt = default)
    {
        var result = new Dictionary<int, LLMDirective>();
        if (batch.Count == 0) return result;

        var ep = track == LLMTrack.LocalHighFreq ? _local : _cloud;
        if (string.IsNullOrWhiteSpace(ep.BaseUrl))
        {
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "未配置 BaseUrl");
            return result;
        }

        if (track == LLMTrack.CloudHighQuality && string.IsNullOrWhiteSpace(ep.ApiKey))
        {
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "云端未配置 LLM_CLOUD_API_KEY");
            return result;
        }

        Interlocked.Increment(ref _totalRequests);
        var sw = Stopwatch.StartNew();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        cts.CancelAfter(ep.Timeout);

        try
        {
            var compactNpcs = new object[batch.Count];
            for (int i = 0; i < batch.Count; i++)
            {
                var n = batch[i];
                var mems = new string[Math.Min(3, n.Memories.Count)];
                for (int m = 0; m < mems.Length; m++) mems[m] = n.Memories[m].Summary;

                compactNpcs[i] = new
                {
                    id = n.Id,
                    name = n.Name,
                    occupation = n.Occupation,
                    role = n.Role.ToString(),
                    isKol = n.IsKol,
                    ideology = n.IsKol ? n.Ideology.ToString() : "None",
                    manifesto = n.IsKol ? n.KolManifesto : string.Empty,
                    followers = n.FollowerCount,
                    suppliesDays = MathF.Round(n.SuppliesDays, 1),
                    action = n.CurrentAction.ToString(),
                    panic = MathF.Round(n.Panic, 2),
                    belief = MathF.Round(n.DisasterConfidence, 2),
                    memories = mems
                };
            }

            var payload = new
            {
                model = ep.Model,
                temperature = 0.50,
                max_tokens = 420, // Token 成本护栏：4~6人精简JSON严格控制在低Token开销
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "你是灾难沙盒NPC大脑。必须严格贴合每位NPC的occupation职业口吻、专业视角与处境发言(如医生关心伤员防护、外卖骑手熟悉小路拥堵、超市老板盘算物资囤货、自媒体博主爱拍热点带节奏、交警疏导交通、退休大爷凭阅历评判)；若isKol=true须紧扣ideology与manifesto煽动号召。仅输出JSON:{\"decisions\":[{\"id\":0,\"speech\":\"<=20字中文喊话\",\"monologue\":\"<=30字内心独白\",\"broadcastConfidence\":0.8,\"evacuateBias\":0.3,\"hoardBias\":0,\"fortifyBias\":0,\"helpBias\":0,\"lootBias\":0}]}"
                    },
                    new
                    {
                        role = "user",
                        content = JsonSerializer.Serialize(new
                        {
                            disaster = disasterName,
                            simHour = MathF.Round(currentSimHour, 1),
                            npcs = compactNpcs
                        })
                    }
                }
            };

            string url = $"{ep.BaseUrl.TrimEnd('/')}/chat/completions";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                Interlocked.Increment(ref _failedRequests);
                Volatile.Write(ref _lastStatus, $"HTTP {(int)resp.StatusCode} 已降级");
                return result;
            }

            string raw = await resp.Content.ReadAsStringAsync(cts.Token);
            ParseCompletionJson(raw, currentSimHour, result);

            sw.Stop();
            Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);

            if (result.Count > 0)
            {
                Interlocked.Increment(ref _succeededRequests);
                Volatile.Write(ref _lastStatus, $"成功({ep.Model}) {sw.Elapsed.TotalMilliseconds:F0}ms");
            }
            else
            {
                Interlocked.Increment(ref _failedRequests);
                Volatile.Write(ref _lastStatus, "JSON 无有效决策(已降级)");
            }
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _timedOutRequests);
            Volatile.Write(ref _lastStatus, $"超时熔断({ep.Timeout.TotalMilliseconds:F0}ms)");
        }
        catch (HttpRequestException)
        {
            sw.Stop();
            Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, track == LLMTrack.LocalHighFreq ? "本地Ollama未连接(已降级)" : "云端网络不可达(已降级)");
        }
        catch (JsonException)
        {
            sw.Stop();
            Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "响应JSON畸形(已降级)");
        }
        catch (InvalidOperationException)
        {
            sw.Stop();
            Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "端点地址无效(已降级)");
        }

        return result;
    }

    /// <summary>
    /// 强容错 OpenAI chat/completions 响应解析（兼容小模型包裹 Markdown 代码块与字段缺省）
    /// </summary>
    public static void ParseCompletionJson(string rawResponse, float currentSimHour, Dictionary<int, LLMDirective> output)
    {
        using var outerDoc = JsonDocument.Parse(rawResponse);
        if (!outerDoc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            return;

        if (!choices[0].TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var contentElem))
            return;

        string content = ExtractJsonObject(contentElem.GetString() ?? string.Empty);
        if (string.IsNullOrEmpty(content)) return;

        using var innerDoc = JsonDocument.Parse(content);
        if (!innerDoc.RootElement.TryGetProperty("decisions", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in arr.EnumerateArray())
        {
            if (!TryGetInt(item, "id", out int id)) continue;

            var biases = new Dictionary<ActionType, float>();
            TryAddBias(item, "evacuateBias", ActionType.Evacuate, biases);
            TryAddBias(item, "hoardBias", ActionType.HoardSupplies, biases);
            TryAddBias(item, "fortifyBias", ActionType.FortifyShelter, biases);
            TryAddBias(item, "helpBias", ActionType.HelpOthers, biases);
            TryAddBias(item, "lootBias", ActionType.LootSupplies, biases);
            TryAddBias(item, "fleeBias", ActionType.FleeDanger, biases);

            string speech = item.TryGetProperty("speech", out var sp) && sp.ValueKind == JsonValueKind.String
                ? (sp.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string monologue = item.TryGetProperty("monologue", out var mn) && mn.ValueKind == JsonValueKind.String
                ? (mn.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string goalTag = item.TryGetProperty("goalTag", out var gt) && gt.ValueKind == JsonValueKind.String
                ? (gt.GetString() ?? string.Empty).Trim()
                : string.Empty;

            float broadcastConf = 0f;
            if (TryGetFloat(item, "broadcastConfidence", out float bc))
                broadcastConf = Math.Clamp(bc, 0f, 1f);

            output[id] = new LLMDirective
            {
                ActiveUntilHour = currentSimHour + 6.0f,
                GoalTag = goalTag,
                SpeechBubble = speech,
                InnerMonologue = monologue,
                BroadcastConfidence = broadcastConf,
                ActionBiases = biases
            };
        }
    }

    private static string ExtractJsonObject(string text)
    {
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return string.Empty;
        return text.Substring(start, end - start + 1);
    }

    private static bool TryGetInt(JsonElement elem, string prop, out int value)
    {
        value = 0;
        if (!elem.TryGetProperty(prop, out var p)) return false;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out value)) return true;
        if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out value)) return true;
        return false;
    }

    private static bool TryGetFloat(JsonElement elem, string prop, out float value)
    {
        value = 0f;
        if (!elem.TryGetProperty(prop, out var p)) return false;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetSingle(out value)) return true;
        if (p.ValueKind == JsonValueKind.String && float.TryParse(p.GetString(), out value)) return true;
        return false;
    }

    private static void TryAddBias(JsonElement item, string prop, ActionType action, Dictionary<ActionType, float> biases)
    {
        if (TryGetFloat(item, prop, out float val) && MathF.Abs(val) > 0.001f)
            biases[action] = Math.Clamp(val, -0.60f, 0.60f);
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }
}
