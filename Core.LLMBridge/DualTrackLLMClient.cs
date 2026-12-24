using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    public static LLMTrackEndpoint CreateLocalOllama(string? model = null, string? baseUrl = null, int? timeoutMs = null)
    {
        int resolvedTimeout = timeoutMs ?? (int.TryParse(Environment.GetEnvironmentVariable("LLM_LOCAL_TIMEOUT_MS"), out int envMs) ? envMs : 15000);
        return new()
        {
            BaseUrl = string.IsNullOrWhiteSpace(baseUrl)
                ? (Environment.GetEnvironmentVariable("LLM_LOCAL_BASE_URL") ?? "http://localhost:11434/v1")
                : baseUrl,
            ApiKey = Environment.GetEnvironmentVariable("LLM_LOCAL_API_KEY") ?? "ollama",
            Model = string.IsNullOrWhiteSpace(model)
                ? (Environment.GetEnvironmentVariable("LLM_LOCAL_MODEL") ?? "qwen2.5:3b")
                : model,
            Timeout = TimeSpan.FromMilliseconds(Math.Clamp(resolvedTimeout, 500, 120000))
        };
    }

    public static LLMTrackEndpoint CreateCloudFromEnvironment(string? modelOverride = null, int? timeoutMs = null)
    {
        string cloudKey = Environment.GetEnvironmentVariable("LLM_CLOUD_API_KEY")
                          ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                          ?? string.Empty;

        string defaultBase = "https://generativelanguage.googleapis.com/v1beta/openai";
        string baseUrl = Environment.GetEnvironmentVariable("LLM_CLOUD_BASE_URL") ?? defaultBase;
        string model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride
            : (Environment.GetEnvironmentVariable("LLM_CLOUD_MODEL") ?? "gemini-3.5-flash-lite");

        int resolvedTimeout = timeoutMs ?? (int.TryParse(Environment.GetEnvironmentVariable("LLM_CLOUD_TIMEOUT_MS"), out int envMs) ? envMs : 15000);

        return new LLMTrackEndpoint
        {
            BaseUrl = baseUrl,
            ApiKey = cloudKey,
            Model = model,
            Timeout = TimeSpan.FromMilliseconds(Math.Clamp(resolvedTimeout, 500, 120000))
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
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // 关键：禁用默认把所有中文转义成 \uXXXX，避免内层 userTextJson 变成字面 \u 乱码导致 Token 暴涨 3 倍且削弱中文理解！
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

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
    /// 异步批量决策接口：将 1~6 名 NPC 打包进一次请求，支持多模态现场图片识别（Vision）、NPC/KOL @回复互动、图片表情贴纸、自由工具发明与自主外交
    /// </summary>
    public async Task<Dictionary<int, LLMDirective>> DecideBatchAsync(
        IReadOnlyList<NPCAgent> batch,
        string disasterName,
        float currentSimHour,
        LLMTrack track = LLMTrack.LocalHighFreq,
        CancellationToken externalCt = default,
        IReadOnlyList<object>? activeKolIntel = null,
        IReadOnlyList<object>? recentChats = null,
        string? sceneImageBase64 = null,
        float remainingCountdownHours = 12f,
        int unaffiliatedCount = 0,
        int maxKols = 5,
        string? archiveCatalogHint = null,
        IReadOnlyList<string>? recentEvents = null)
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
                    job = n.Occupation,
                    traits = BuildTraitSummary(n.Traits, n.Role),
                    persona = string.IsNullOrWhiteSpace(n.PersonaBio) ? null : n.PersonaBio,
                    isKol = n.IsKol,
                    doctrine = n.IsKol ? (!string.IsNullOrWhiteSpace(n.CustomDoctrineName) ? n.CustomDoctrineName : n.Ideology.ToString()) : null,
                    manifesto = n.IsKol && !string.IsNullOrWhiteSpace(n.KolManifesto) ? n.KolManifesto : null,
                    followingKolId = n.FollowingKolId ?? -1,
                    followers = n.IsKol ? (int?)n.FollowerCount : null,
                    factionSupplies = n.IsKol ? (float?)MathF.Round(n.FactionSupplies, 1) : null,
                    alliedKolId = n.AlliedKolId,
                    tool = n.EquippedTool?.Name,
                    gen = n.SurvivedGenerations > 0 ? $"老兵(已活{n.SurvivedGenerations}轮)" : null,
                    pastLessons = n.VeteranLessons.Count > 0 ? string.Join("；", n.VeteranLessons.Take(2)) : null,
                    pastToolHint = !string.IsNullOrWhiteSpace(n.VeteranBestToolHint) ? n.VeteranBestToolHint : null,
                    studiedCase = n.HasStudiedArchive && !string.IsNullOrWhiteSpace(n.StudiedArchiveBrief) ? n.StudiedArchiveBrief : null,
                    foodDays = MathF.Round(n.SuppliesDays, 1),
                    hp = MathF.Round(n.Health, 2),
                    safe = n.InSafeZone,
                    action = n.CurrentAction.ToString(),
                    mem = mems.Length > 0 ? mems : null
                };
            }

            string phaseDesc = remainingCountdownHours > 0f
                ? $"灾前倒计时(距爆发还剩{MathF.Round(remainingCountdownHours, 1)}小时)"
                : $"灾难已爆发(灾后第{MathF.Round(MathF.Abs(remainingCountdownHours), 1)}小时)";

            int activeKolCount = activeKolIntel?.Count ?? 0;
            int kolSlotsLeft = Math.Max(0, maxKols - activeKolCount);

            string userTextJson = JsonSerializer.Serialize(new
            {
                disaster = disasterName,
                phase = phaseDesc,
                remainingHours = MathF.Round(remainingCountdownHours, 1),
                unaffiliatedCitizens = unaffiliatedCount,
                maxKols,
                kolSlotsLeft,
                archiveCatalog = string.IsNullOrWhiteSpace(archiveCatalogHint) ? null : archiveCatalogHint,
                simHour = MathF.Round(currentSimHour, 1),
                activeKols = activeKolIntel ?? Array.Empty<object>(),
                recentEvents = (recentEvents != null && recentEvents.Count > 0) ? recentEvents : null,
                recentChats = recentChats ?? Array.Empty<object>(),
                npcs = compactNpcs
            }, CompactJsonOptions);

            const string sysPrompt =
                "灾难沙盒全员独立AI自救实验（零外部干预）。你的终极目标是在重大灾难中活到最后，并按自身性格决定是只保自己还是带更多人活下来。单打独斗、寻找车队撤离、去资料馆学历代案例、抱团入伙、自立派系、囤粮固守、抢夺资源、结盟互助、帮派互斗或自造工具，全部由你结合job、traits、粮食与灾情自主推理，严禁千篇一律！严格输出纯JSON。\n" +
                "1)必写字段:id,chosenAction(LiveNormally/Evacuate/HoardSupplies/FortifyShelter/HelpOthers/LootSupplies/FleeDanger),targetIntent(north_camp/supermarket/hospital/library/rally_crowd/follow_kol/stay/roam),followKolId(非KOL自由决定:若你推理后认同并决定加入/继续追随activeKols中某领袖以共享公粮与工具则填其整数id,若决定单打独斗或脱离则填-1;KOL填-1;嘴上答应入伙必须写对应id!),sticker(fire_panic/salute_rally/skeptic_eye/angry_fight/craft_idea/medic_heart/hungry_cry/ally_shake/knife_betray/car_go/sos_help/skull_danger),speech(<=18字),monologue(<=22字)。persona为空时补<=18字带性格特点与弱点的人格。\n" +
                "2)自主建派(可选):当kolSlotsLeft>0且isKol=false时,如果你结合性格与职业推理认为单干或现有路线不靠谱、由你带队更能活下去或想掌控资源,可自由填\"becomeKol\":true,\"doctrineName\":\"原创派系名\",\"manifesto\":\"20字内主张\"招人;不想出头则省略。\n" +
                "3)KOL策略与外交(可选):KOL可自主判断留城rally_crowd拉人囤粮还是带队撤离;当activeKols>=2人时,KOL按自身性格与生存利益自由决定是否用diplomacy:{action(ally/smear/steal_supplies/lure_hazard/backstab),targetId,reason}结盟互济或打压抢粮,也可互不干涉。\n" +
                "4)跨世记忆、死讯争斗、资料馆与互动(可选):留意recentEvents中的全城最新死讯(及死因)与争斗，自主趋利避害!若你是gen老兵且带pastLessons，说明你真实保留了前几轮生还记忆，可自主运用或保密!若archiveCatalog非空,可设targetIntent=\"library\"去抗灾资料馆学习;若持有studiedCase请结合历史流程优化决策!craftTool:{name,desc,fire,medical,combat,shield,mobility};replyToId(回复recentChats中speakerId);visualNote(有图时写目击)。\n" +
                "示例:{\"decisions\":[{\"id\":1,\"persona\":\"强硬务实且多疑,只信实力\",\"chosenAction\":\"HoardSupplies\",\"targetIntent\":\"rally_crowd\",\"followKolId\":-1,\"becomeKol\":true,\"doctrineName\":\"铁壁固守团\",\"manifesto\":\"盲目撤离易堵死,囤粮加固活下去!\",\"sticker\":\"craft_idea\",\"speech\":\"别盲目乱跑,跟我囤粮守防线!\",\"monologue\":\"拉起自己队伍更有活路\"},{\"id\":2,\"chosenAction\":\"HelpOthers\",\"targetIntent\":\"follow_kol\",\"followKolId\":0,\"replyToId\":0,\"sticker\":\"salute_rally\",\"speech\":\"算我一个,大家一起活下去!\",\"monologue\":\"抱团分公粮工具存活率更高\"}]}";

            bool useVision = !string.IsNullOrWhiteSpace(sceneImageBase64);
            string url = $"{ep.BaseUrl.TrimEnd('/')}/chat/completions";

            string BuildPayloadJson(bool includeImage)
            {
                object userContent = includeImage
                    ? new object[]
                    {
                        new { type = "text", text = userTextJson },
                        new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{sceneImageBase64}" } }
                    }
                    : userTextJson;

                var messages = new object[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userContent }
                };

                // 本地轨道（Strata / llama-server / Qwen4-35B-A3B 等）：关闭冗长思考链并由客户端强容错提取 JSON，
                // 避免 structured_output_failed (502) 且实测速度提升至 ~49 tok/s！
                if (track == LLMTrack.LocalHighFreq)
                {
                    return JsonSerializer.Serialize(new
                    {
                        model = ep.Model,
                        temperature = 0.65,
                        max_tokens = 2048,
                        chat_template_kwargs = new { enable_thinking = false },
                        messages
                    }, CompactJsonOptions);
                }

                return JsonSerializer.Serialize(new
                {
                    model = ep.Model,
                    temperature = 0.65,
                    max_tokens = 1400,
                    response_format = new { type = "json_object" },
                    messages
                }, CompactJsonOptions);
            }

            async Task<HttpResponseMessage> PostAsync(bool includeImage)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                req.Content = new StringContent(BuildPayloadJson(includeImage), Encoding.UTF8, "application/json");
                return await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            }

            using var firstResp = await PostAsync(useVision);
            HttpResponseMessage activeResp = firstResp;
            HttpResponseMessage? fallbackResp = null;

            // 若目标端点当前加载的是纯文本模型不支持 image_url (400/415/422)，自动无感降级纯文本重试！
            if (useVision && ((int)firstResp.StatusCode is 400 or 415 or 422))
            {
                useVision = false;
                fallbackResp = await PostAsync(includeImage: false);
                activeResp = fallbackResp;
            }

            try
            {
                if (!activeResp.IsSuccessStatusCode)
                {
                    Interlocked.Increment(ref _failedRequests);
                    Volatile.Write(ref _lastStatus, $"HTTP {(int)activeResp.StatusCode} 已降级");
                    return result;
                }

                string raw = await activeResp.Content.ReadAsStringAsync(cts.Token);
                ParseCompletionJson(raw, currentSimHour, result);

                sw.Stop();
                Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);

                if (result.Count > 0)
                {
                    Interlocked.Increment(ref _succeededRequests);
                    string vTag = useVision ? "👁️看图+" : "";
                    Volatile.Write(ref _lastStatus, $"{vTag}成功({ep.Model}) {sw.Elapsed.TotalMilliseconds:F0}ms");
                }
                else
                {
                    Interlocked.Increment(ref _failedRequests);
                    Volatile.Write(ref _lastStatus, "JSON 无有效决策(已降级)");
                }
            }
            finally
            {
                fallbackResp?.Dispose();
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

            string? proposedDoctrine = item.TryGetProperty("doctrineName", out var dn) && dn.ValueKind == JsonValueKind.String
                ? (dn.GetString() ?? string.Empty).Trim()
                : null;
            if (string.IsNullOrWhiteSpace(proposedDoctrine)) proposedDoctrine = null;

            string? proposedManifesto = item.TryGetProperty("manifesto", out var mf) && mf.ValueKind == JsonValueKind.String
                ? (mf.GetString() ?? string.Empty).Trim()
                : null;
            if (string.IsNullOrWhiteSpace(proposedManifesto)) proposedManifesto = null;

            // 解析自由发明的武器/工具（自动归一化防止超模，总物理权重 <= 1.8）
            CraftedTool? inventedTool = null;
            if (item.TryGetProperty("craftTool", out var ct) && ct.ValueKind == JsonValueKind.Object)
            {
                string tName = ct.TryGetProperty("name", out var tn) && tn.ValueKind == JsonValueKind.String ? (tn.GetString() ?? string.Empty).Trim() : string.Empty;
                if (!string.IsNullOrWhiteSpace(tName))
                {
                    if (tName.Length > 18) tName = tName[..18];
                    string tDesc = ct.TryGetProperty("desc", out var td) && td.ValueKind == JsonValueKind.String ? (td.GetString() ?? string.Empty).Trim() : string.Empty;
                    float fire = TryGetFloat(ct, "fire", out float fv) ? MathF.Max(0f, fv) : 0f;
                    float med = TryGetFloat(ct, "medical", out float mv) ? MathF.Max(0f, mv) : 0f;
                    float combat = TryGetFloat(ct, "combat", out float cv) ? MathF.Max(0f, cv) : 0f;
                    float shield = TryGetFloat(ct, "shield", out float sv) ? MathF.Max(0f, sv) : 0f;
                    float mob = TryGetFloat(ct, "mobility", out float mbv) ? MathF.Max(0f, mbv) : 0f;

                    // 兼容大模型输出 1~5 分制打分：先按最大值等比缩放到 [0,1] 保留真实主次权重，再钳位总强度 <= 1.8
                    float peak = MathF.Max(fire, MathF.Max(med, MathF.Max(combat, MathF.Max(shield, mob))));
                    if (peak > 1.0f)
                    {
                        float invPeak = 1.0f / peak;
                        fire *= invPeak; med *= invPeak; combat *= invPeak; shield *= invPeak; mob *= invPeak;
                    }

                    float sum = fire + med + combat + shield + mob;
                    if (sum > 1.8f)
                    {
                        float scale = 1.8f / sum;
                        fire *= scale; med *= scale; combat *= scale; shield *= scale; mob *= scale;
                    }
                    if (sum > 0.10f)
                    {
                        inventedTool = new CraftedTool
                        {
                            Name = tName,
                            Description = tDesc,
                            FireSuppression = fire,
                            MedicalProtection = med,
                            CombatPower = combat,
                            BlastShielding = shield,
                            MobilityUtility = mob
                        };
                    }
                }
            }

            // 解析 AI 自主外交指令
            AIDiplomacyOrder? dipOrder = null;
            if (item.TryGetProperty("diplomacy", out var dp) && dp.ValueKind == JsonValueKind.Object)
            {
                string dAct = dp.TryGetProperty("action", out var da) && da.ValueKind == JsonValueKind.String ? (da.GetString() ?? string.Empty).Trim() : string.Empty;
                if (!string.IsNullOrWhiteSpace(dAct) && !dAct.Equals("none", StringComparison.OrdinalIgnoreCase) && TryGetInt(dp, "targetId", out int targetId) && targetId >= 0)
                {
                    string dReason = dp.TryGetProperty("reason", out var dr) && dr.ValueKind == JsonValueKind.String ? (dr.GetString() ?? string.Empty).Trim() : string.Empty;
                    dipOrder = new AIDiplomacyOrder(dAct, targetId, dReason);
                }
            }

            // 解析纯 AI 独立人格与直接自主决策字段（persona / chosenAction / targetIntent / becomeKol / followKolId）
            string? proposedPersona = item.TryGetProperty("persona", out var psEl) && psEl.ValueKind == JsonValueKind.String
                ? (psEl.GetString() ?? string.Empty).Trim()
                : null;
            if (string.IsNullOrWhiteSpace(proposedPersona)) proposedPersona = null;

            ActionType? chosenAction = null;
            if (item.TryGetProperty("chosenAction", out var caEl) && caEl.ValueKind == JsonValueKind.String)
            {
                string caStr = (caEl.GetString() ?? string.Empty).Trim();
                if (Enum.TryParse<ActionType>(caStr, ignoreCase: true, out var parsedAct) && parsedAct != ActionType.Dead)
                    chosenAction = parsedAct;
            }

            string targetIntent = item.TryGetProperty("targetIntent", out var tiEl) && tiEl.ValueKind == JsonValueKind.String
                ? (tiEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;

            bool wantBecomeKol = item.TryGetProperty("becomeKol", out var bkEl) && bkEl.ValueKind == JsonValueKind.True;

            int? wantFollowKolId = null;
            if (TryGetInt(item, "followKolId", out int fkId) && fkId >= -1 && fkId != id)
                wantFollowKolId = fkId;

            // 解析 @回复对象、图片表情贴纸与视觉观察记录
            int? replyToId = null;
            if (TryGetInt(item, "replyToId", out int rId) && rId >= 0 && rId != id)
                replyToId = rId;

            string stickerId = item.TryGetProperty("sticker", out var stEl) && stEl.ValueKind == JsonValueKind.String
                ? (stEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;

            string visualNote = item.TryGetProperty("visualNote", out var vnEl) && vnEl.ValueKind == JsonValueKind.String
                ? (vnEl.GetString() ?? string.Empty).Trim()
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
                ActionBiases = biases,
                ProposedPersona = proposedPersona,
                ChosenAction = chosenAction,
                TargetIntent = targetIntent,
                WantBecomeKol = wantBecomeKol,
                WantFollowKolId = wantFollowKolId,
                ProposedDoctrineName = proposedDoctrine,
                ProposedManifesto = proposedManifesto,
                InventedTool = inventedTool,
                DiplomacyOrder = dipOrder,
                ReplyToNpcId = replyToId,
                StickerId = stickerId,
                VisualObservation = visualNote
            };
        }
    }

    /// <summary>
    /// 从性格基因提炼 2~3 个鲜明中文性格标签，彻底拉开全城 50 位独立 AI 灵魂的立场光谱（防止全城同质化）
    /// </summary>
    private static string BuildTraitSummary(AgentTraits t, AgentRole role)
    {
        var tags = new List<string>(4);

        if (t.Skepticism >= 0.65f) tags.Add("怀疑权威");
        else if (t.AuthorityTrust >= 0.68f) tags.Add("信赖秩序");

        if (t.Altruism <= 0.32f) tags.Add("极度利己");
        else if (t.Altruism >= 0.72f) tags.Add("热心利他");

        if (t.Conformity <= 0.34f) tags.Add("极有主见");
        else if (t.Conformity >= 0.70f) tags.Add("易从众抱团");

        if (t.RiskAversion >= 0.68f) tags.Add("警惕避险");
        else if (t.RiskAversion <= 0.32f) tags.Add("冒险强硬");

        if (role is AgentRole.CommunityLeader or AgentRole.Police or AgentRole.Doctor or AgentRole.Engineer && tags.Count < 3)
            tags.Add("专业威望");

        if (tags.Count == 0)
            tags.Add(t.Skepticism >= 0.50f ? "独立务实" : "谨慎观望");

        return string.Join("/", tags.Take(3));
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
