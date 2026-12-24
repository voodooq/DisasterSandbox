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
            Timeout = TimeSpan.FromMilliseconds(Math.Clamp(resolvedTimeout, 500, 60000))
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
            Timeout = TimeSpan.FromMilliseconds(Math.Clamp(resolvedTimeout, 500, 60000))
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
        int unaffiliatedCount = 0)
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
                    persona = n.PersonaBio,
                    isKol = n.IsKol,
                    doctrine = n.IsKol ? (!string.IsNullOrWhiteSpace(n.CustomDoctrineName) ? n.CustomDoctrineName : n.Ideology.ToString()) : string.Empty,
                    manifesto = n.IsKol ? n.KolManifesto : string.Empty,
                    followingKolId = n.FollowingKolId ?? -1,
                    followers = n.FollowerCount,
                    factionSupplies = MathF.Round(n.FactionSupplies, 1),
                    alliedKolId = n.AlliedKolId,
                    equippedTool = n.EquippedTool?.Name ?? string.Empty,
                    suppliesDays = MathF.Round(n.SuppliesDays, 1),
                    health = MathF.Round(n.Health, 2),
                    inSafeZone = n.InSafeZone,
                    action = n.CurrentAction.ToString(),
                    memories = mems
                };
            }

            string phaseDesc = remainingCountdownHours > 0f
                ? $"灾前倒计时(距爆发还剩{MathF.Round(remainingCountdownHours, 1)}小时)"
                : $"灾难已爆发(灾后第{MathF.Round(MathF.Abs(remainingCountdownHours), 1)}小时)";

            string userTextJson = JsonSerializer.Serialize(new
            {
                disaster = disasterName,
                phase = phaseDesc,
                remainingHours = MathF.Round(remainingCountdownHours, 1),
                unaffiliatedCitizens = unaffiliatedCount,
                simHour = MathF.Round(currentSimHour, 1),
                activeKols = activeKolIntel ?? Array.Empty<object>(),
                recentChats = recentChats ?? Array.Empty<object>(),
                npcs = compactNpcs
            });

            const string sysPrompt =
                "你是全员独立AI人格灾难沙盒大脑。每个NPC都是完全独立思考的人，无任何预设剧本，一切灾难选择全由你为他独立生成！" +
                "1)若persona为空，先结合其name与occupation原创一句鲜明独立人格persona(<=26字，含性格/执念/软肋)；若已有persona则严格保持其一贯人格；" +
                "2)必须由你亲自决定chosenAction(七选一:LiveNormally/Evacuate/HoardSupplies/FortifyShelter/HelpOthers/LootSupplies/FleeDanger)与targetIntent(north_camp/supermarket/hospital/rally_crowd/follow_kol/stay/roam)；若附带3D现场截图，把目击细节写入visualNote并影响决策；" +
                "3)KOL核心领袖战略(极其重要！)：若isKol=true或准备becomeKol=true，且remainingHours>4(灾难尚未爆发、仍有时间)，不要一个人急着Evacuate跑出城！应先留在城内选HelpOthers或HoardSupplies并设targetIntent=rally_crowd，主动前往人群密集区演讲拉拢更多unaffiliatedCitizens加入自己阵营并筹备公粮；直到你自己判断时间紧迫(如remainingHours<=4、已爆发、险情逼近或队伍壮大成型)时，再由你自己果断改选Evacuate率领全阵营撤离！" +
                "4)自主创派与站队：若isKol=false且有领袖欲可在activeKols未满时设becomeKol=true并自创doctrineName(<=12字)与manifesto(<=24字)；若不建派，可依activeKols与recentChats亲自选followKolId(某KOL的id，-1表示独立/叛逃，-2保持现状)；" +
                "5)积极互动：阅读recentChats可填replyToId回复某人，配一张图片表情sticker(fire_panic/salute_rally/skeptic_eye/angry_fight/craft_idea/medic_heart/hungry_cry/ally_shake/knife_betray/car_go/sos_help/skull_danger)；" +
                "6)若isKol=true，可依activeKols自主决定diplomacy(ally/steal_supplies/smear/lure_hazard/backstab/none,targetId,reason)；" +
                "7)不限道具类型！若equippedTool为空且遇危机，NPC可自发发明任意武器或抗灾工具填入craftTool(name<=12字,desc<=24字,fire/medical/combat/shield/mobility五项0~1效应)。" +
                "仅输出严格JSON:{\"decisions\":[{\"id\":0,\"persona\":\"\",\"chosenAction\":\"HelpOthers\",\"targetIntent\":\"rally_crowd\",\"becomeKol\":false,\"followKolId\":-2,\"replyToId\":-1,\"sticker\":\"salute_rally\",\"visualNote\":\"\",\"speech\":\"<=22字中文发言\",\"monologue\":\"<=30字独白\",\"broadcastConfidence\":0.8,\"evacuateBias\":0.2,\"hoardBias\":0,\"fortifyBias\":0,\"helpBias\":0.5,\"lootBias\":0,\"doctrineName\":\"\",\"manifesto\":\"\",\"craftTool\":{\"name\":\"\",\"desc\":\"\",\"fire\":0,\"medical\":0,\"combat\":0,\"shield\":0,\"mobility\":0},\"diplomacy\":{\"action\":\"none\",\"targetId\":-1,\"reason\":\"\"}}]}";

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
                    });
                }

                return JsonSerializer.Serialize(new
                {
                    model = ep.Model,
                    temperature = 0.65,
                    max_tokens = 1400,
                    response_format = new { type = "json_object" },
                    messages
                });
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
                    float fire = TryGetFloat(ct, "fire", out float fv) ? Math.Clamp(fv, 0f, 1f) : 0f;
                    float med = TryGetFloat(ct, "medical", out float mv) ? Math.Clamp(mv, 0f, 1f) : 0f;
                    float combat = TryGetFloat(ct, "combat", out float cv) ? Math.Clamp(cv, 0f, 1f) : 0f;
                    float shield = TryGetFloat(ct, "shield", out float sv) ? Math.Clamp(sv, 0f, 1f) : 0f;
                    float mob = TryGetFloat(ct, "mobility", out float mbv) ? Math.Clamp(mbv, 0f, 1f) : 0f;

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
