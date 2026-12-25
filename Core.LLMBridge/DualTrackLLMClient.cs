using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.World;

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
    private double _lastTtftMs;
    private double _lastGenMs;
    private int _lastPromptChars;
    private int _lastOutputChars;
    private string _lastStatus = "就绪";

    public int TotalRequests => Volatile.Read(ref _totalRequests);
    public int SucceededRequests => Volatile.Read(ref _succeededRequests);
    public int TimedOutRequests => Volatile.Read(ref _timedOutRequests);
    public int FailedRequests => Volatile.Read(ref _failedRequests);
    public double LastLatencyMs => Volatile.Read(ref _lastLatencyMs);
    public double LastTtftMs => Volatile.Read(ref _lastTtftMs);
    public double LastGenMs => Volatile.Read(ref _lastGenMs);
    public int LastPromptChars => Volatile.Read(ref _lastPromptChars);
    public int LastOutputChars => Volatile.Read(ref _lastOutputChars);
    public string LastStatus => Volatile.Read(ref _lastStatus);

    /// <summary>
    /// 字节级 100% 静态固定的单人流式 System Prompt（整局永不变化，最大化命中本地 Strata/Ollama/llama.cpp KV Prefix Cache，将 Prefill 耗时压至最低！）
    /// 所有随 NPC 与阶段变化的可选指令提示统一移入 user JSON 的 activeHints 字段。
    /// </summary>
    public const string StaticSingleStreamingSystemPrompt =
        "你是灾难沙盒中一名完全独立的AI灵魂(零外部干预)。你肩负两项同等重要的核心目标：①保护自己活下去；②在灾难爆发前，积极与同伴@交流互通线索、寻找专家协作并提交crisisAction从根源彻底化解灾难(化解成功可让全城全员生还)！请结合job、me.body(性别/年龄/体型/体能)、traits、myClues、crisisBoard、spatial.sectorHazard、spatial.shelters与recentChats自主决策。\n" +
        "多元策略(完全自由)：①灾前交流破局：主动用replyToId与同伴@对话核对线索，综合myClues与publicClues提交crisisAction:{approach(<=32字具体排查/实验/干扰/中和/和谈方案),partnerNpcId}推进破解；②自建防空洞/防毒舱/抗寒营/防火堡(shelterAction)囤粮坚守；③自造对症工具(craftTool，防毒/口罩/呼吸器请填高medical)；④交互共决推举KOL抱团或单打独斗，临危也可前往城郊停机坪(helipad)整备乘机。\n" +
        "严格仅输出单个纯JSON对象。\n" +
        "1)必写:id,monologue(<=24字真实推理),speech(<=20字喊话),chosenAction(LiveNormally/Evacuate/HoardSupplies/FortifyShelter/HelpOthers/LootSupplies/FleeDanger),followKolId(非KOL加入/续跟activeKols填其id,单干或脱离填-1;KOL填-1),sticker(fire_panic/salute_rally/skeptic_eye/angry_fight/craft_idea/medic_heart/hungry_cry/ally_shake/knife_betray/car_go/sos_help/skull_danger),movePlan:{mode(goto_npc/goto_point/goto_landmark/patrol_crowd/hold/evade),targetNpcId,targetPos([x,z]),landmark(hospital/library/supermarket/north_camp/helipad/center),style(road_orderly/shortcut_offroad/detour_safe),reason(<=12字)}。persona为空时补<=18字带弱点人格。\n" +
        "2)可选字段(按user.activeHints按需使用):crisisAction:{approach(<=32字具体破局方案),partnerNpcId};shareClue;replyToId;shelterAction:{type(build/enter/reinforce/stock_food),name,kind(bunker/bio/thermal/firebreak),shelterId,foodDays};craftTool:{name,desc,fire,medical,combat,shield,mobility};aidAction:{type(beg_help/heal/share_food/rescue/calm/share_tool),targetId,note};studyCaseId;studyInsight(<=28字客观通用规律);teachNpcId;becomeKol;doctrineName;manifesto;endorseNpcId;stepDownKol;diplomacy:{action(ally/smear/steal_supplies/lure_hazard/backstab),targetId,reason};legacyAction:{carrierType(shelter_capsule/radio_beacon/entrusted_note/site_inscription),message(<=120字自由内容,执行会暂停移动逃生并耗体力),targetNpcId}。\n" +
        "格式参考(策略完全自决):{\"id\":5,\"monologue\":\"结合基站谐振与断层线索,找工程师联手排查源头\",\"speech\":\"@老周 气象台捕到次声谐振,快一起核对断层参数!\",\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"replyToId\":3,\"crisisAction\":{\"approach\":\"联合工程师比对气象台次声谐振与断层读数锁定源头\",\"partnerNpcId\":3},\"sticker\":\"craft_idea\",\"movePlan\":{\"mode\":\"goto_npc\",\"targetNpcId\":3,\"style\":\"shortcut_offroad\",\"reason\":\"找专家会面破局\"}}";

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
        IReadOnlyList<string>? recentEvents = null,
        string? disasterDetail = null)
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
                    body = n.GetDemographicBriefForAi(),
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

            string? shortDetail = string.IsNullOrWhiteSpace(disasterDetail)
                ? null
                : (disasterDetail.Length > 76 ? disasterDetail[..76] : disasterDetail);

            string userTextJson = JsonSerializer.Serialize(new
            {
                disaster = disasterName,
                disasterBrief = shortDetail,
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
    /// 【单人真 SSE 流式推理接口（stream: true）】：每次只驱动 1 位独立 AI 灵魂，逐 Token 实时回调内心独白与发言，
    /// 彻底告别批量调用与批量涌现，支持完全自主路线规划（movePlan）与动态灾前危机破解尝试（crisisAction）！
    /// </summary>
    public async Task<LLMDirective?> DecideSingleStreamingAsync(
        NPCAgent npc,
        string disasterName,
        float currentSimHour,
        LLMTrack track,
        object spatialContext,
        object? crisisBoard,
        IReadOnlyList<object>? activeKolIntel,
        IReadOnlyList<object>? recentChats,
        IReadOnlyList<string>? recentEvents,
        string? sceneImageBase64,
        float remainingCountdownHours,
        int unaffiliatedCount,
        int maxKols,
        string? archiveCatalogHint,
        Action<int, string, string>? onStreamPartial = null,
        CancellationToken externalCt = default,
        string? visionCaption = null,
        IReadOnlyList<ArchiveIndexEntry>? archiveIndex = null,
        string? disasterDetail = null,
        IReadOnlyList<object>? leaderCandidates = null,
        string? legacyActionHint = null)
    {
        var ep = track == LLMTrack.LocalHighFreq ? _local : _cloud;
        if (string.IsNullOrWhiteSpace(ep.BaseUrl))
        {
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "未配置 BaseUrl");
            return null;
        }
        if (track == LLMTrack.CloudHighQuality && string.IsNullOrWhiteSpace(ep.ApiKey))
        {
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "云端未配置 API Key");
            return null;
        }

        Interlocked.Increment(ref _totalRequests);
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        cts.CancelAfter(ep.Timeout);

        try
        {
            var mems = new string[Math.Min(3, npc.Memories.Count)];
            for (int m = 0; m < mems.Length; m++) mems[m] = npc.Memories[m].Summary;

            var npcPayload = new
            {
                id = npc.Id,
                name = npc.Name,
                job = npc.Occupation,
                body = npc.GetDemographicBriefForAi(),
                traits = BuildTraitSummary(npc.Traits, npc.Role),
                persona = string.IsNullOrWhiteSpace(npc.PersonaBio) ? null : npc.PersonaBio,
                isKol = npc.IsKol,
                doctrine = npc.IsKol ? (!string.IsNullOrWhiteSpace(npc.CustomDoctrineName) ? npc.CustomDoctrineName : npc.Ideology.ToString()) : null,
                manifesto = npc.IsKol && !string.IsNullOrWhiteSpace(npc.KolManifesto) ? npc.KolManifesto : null,
                followingKolId = npc.FollowingKolId ?? -1,
                followers = npc.IsKol ? (int?)npc.FollowerCount : null,
                factionSupplies = npc.IsKol ? (float?)MathF.Round(npc.FactionSupplies, 1) : null,
                alliedKolId = npc.AlliedKolId,
                tool = npc.EquippedTool?.Name,
                gen = npc.SurvivedGenerations > 0 ? $"老兵(已活{npc.SurvivedGenerations}轮)" : null,
                pastLessons = npc.VeteranLessons.Count > 0 ? string.Join("；", npc.VeteranLessons.Take(2)) : null,
                pastToolHint = !string.IsNullOrWhiteSpace(npc.VeteranBestToolHint) ? npc.VeteranBestToolHint : null,
                // 一次性待消化原卷：仅刚借阅时注入本次上下文，消化出 studyInsight 后立刻卸卷置空，确保多轮 O(1) 永不膨胀！
                readingCase = !string.IsNullOrWhiteSpace(npc.PendingArchiveDigestText)
                    ? $"[{(string.IsNullOrWhiteSpace(npc.StudiedArchiveCode) ? "馆藏" : npc.StudiedArchiveCode)}] {npc.PendingArchiveDigestText}"
                    : null,
                myInsights = npc.PersonalInsights.Count > 0 ? npc.PersonalInsights.Take(2).ToArray() : null,
                // 灾前窗口完整传入该 NPC 持有的全部保密线索（不再截断3条）；灾爆后直接置空瘦身 Prompt 避免耗时膨胀
                myClues = (remainingCountdownHours > 0f && crisisBoard != null && npc.KnownClues.Count > 0)
                    ? npc.KnownClues.ToArray()
                    : null,
                foodDays = MathF.Round(npc.SuppliesDays, 1),
                hp = MathF.Round(npc.Health, 2),
                inShelterId = npc.ShelteredInId,
                myAfflictions = npc.HasAnyDistress ? npc.GetCompactDistressTag() : null,
                safe = npc.InSafeZone,
                action = npc.CurrentAction.ToString(),
                mem = mems.Length > 0 ? mems : null
            };

            string phaseDesc = remainingCountdownHours > 0f
                ? $"灾前倒计时(还剩{MathF.Round(remainingCountdownHours, 1)}小时)"
                : $"灾难已爆发(灾后{MathF.Round(MathF.Abs(remainingCountdownHours), 1)}小时)";

            int activeKolCount = activeKolIntel?.Count ?? 0;
            int kolSlotsLeft = Math.Max(0, maxKols - activeKolCount);

            object[]? compactArchiveIndex = null;
            if (archiveIndex != null && archiveIndex.Count > 0)
            {
                int idxCount = Math.Min(6, archiveIndex.Count);
                compactArchiveIndex = new object[idxCount];
                for (int i = 0; i < idxCount; i++)
                {
                    var a = archiveIndex[i];
                    compactArchiveIndex[i] = new
                    {
                        id = a.Code,
                        d = a.Disaster,
                        rate = $"{a.SurvivalPercent}%",
                        tags = a.Tags
                    };
                }
            }

            string? shortDetail = string.IsNullOrWhiteSpace(disasterDetail)
                ? null
                : (disasterDetail.Length > 76 ? disasterDetail[..76] : disasterDetail);

            // 动态可选指令提示统一放入 user JSON 尾部（activeHints），确保 system prompt 字节级 100% 静态固定以命中 KV Prefix Cache！
            bool hasDistressCtx = npc.HasAnyDistress;
            if (!hasDistressCtx && spatialContext != null)
            {
                var ndProp = spatialContext.GetType().GetProperty("nearbyDistress");
                hasDistressCtx = ndProp?.GetValue(spatialContext) != null;
            }
            bool hasArchiveCtx = compactArchiveIndex != null
                || !string.IsNullOrWhiteSpace(archiveCatalogHint)
                || !string.IsNullOrWhiteSpace(npc.PendingArchiveDigestText)
                || npc.PersonalInsights.Count > 0;
            bool hasCrisisCtx = crisisBoard != null;
            bool hasDiplomacyCtx = npc.IsKol && activeKolCount >= 2;

            var hintsSb = new StringBuilder(256);
            if (hasDistressCtx)
                hintsSb.Append("遇险可aidAction(beg_help/heal/share_food/rescue/calm);");
            if (hasCrisisCtx)
            {
                bool pauseAttempts = false;
                bool hasBottleneck = false;
                bool needsKolLeadership = false;
                if (crisisBoard != null)
                {
                    var pProp = crisisBoard.GetType().GetProperty("pauseCrisisAttempts");
                    if (pProp?.GetValue(crisisBoard) is bool pb) pauseAttempts = pb;
                    var kProp = crisisBoard.GetType().GetProperty("needsKolLeadership");
                    if (kProp?.GetValue(crisisBoard) is bool kb) needsKolLeadership = kb;
                    var bProp = crisisBoard.GetType().GetProperty("currentBottlenecks");
                    hasBottleneck = bProp?.GetValue(crisisBoard) != null;
                }

                bool isSpecialist = CrisisSolutionPlan.IsSpecialistOccupation(npc.Occupation);
                bool hasTool = npc.EquippedTool != null;

                if (needsKolLeadership && pauseAttempts)
                {
                    hintsSb.Append("统一组织提示:关键阶段须由正式KOL(率>=2追随者)带队统一完成，单人推进无效！请勿再填crisisAction碰壁，请立即通过社交交互发起倡议建派(becomeKol+doctrineName+manifesto)或推举/响应加入可靠领袖(endorseNpcId/followKolId)凝聚团队，同时可造工具(craftTool)或建掩体;");
                }
                else if (pauseAttempts || (hasBottleneck && !isSpecialist && !hasTool))
                {
                    if (isSpecialist && !hasTool)
                        hintsSb.Append("社会分工提示:当前危机阶段正在冷却或卡在缺特殊工具/装备，请勿重复提交crisisAction碰壁！你是专业人员，优先用craftTool研制对症检测/阻断工具、或推举KOL统筹社区(becomeKol/endorseNpcId)，等装备/冷却就绪后再推进;");
                    else
                        hintsSb.Append("社会分工提示:当前危机阶段正等待核验冷却或专业人员备齐特殊装备/KOL带队，请勿再填crisisAction反复碰壁！请把精力放在同等重要的生存与社区事务：囤粮自保、自建/加固防空洞(shelterAction)、推举或加入KOL凝聚队伍(becomeKol/endorseNpcId/followKolId)或互助施救;");
                }
                else if (npc.KnownClues.Count >= 2 && (isSpecialist || hasTool || npc.IsKol))
                {
                    hintsSb.Append($"灾前窗口:你具备专业/装备或领袖身份且握有{npc.KnownClues.Count}条线索，可与同伴@核对线索、用craftTool研制对症装备、凝聚队伍或提交可落地crisisAction(见currentBottlenecks提示冷却/缺工具/缺KOL则勿碰壁该阶段);");
                }
                else
                {
                    hintsSb.Append("灾前窗口:全城需要合理分工——请积极囤粮自保、自建防空洞、交互推举/加入KOL统筹行动、与同伴@交流线索或用craftTool造防护工具；非专业且空手时切勿盲目提交crisisAction碰壁;");
                }
            }
            if (hasArchiveCtx)
                hintsSb.Append("资料馆:有archiveIndex可填studyCaseId去library;有readingCase须写客观studyInsight(禁写私事);有myInsights可teachNpcId;");
            if (!npc.IsKol)
                hintsSb.Append("社交与KOL:见coLocatedPeers/recentChats鼓励replyToId互动;想带队填becomeKol+doctrineName+manifesto或endorseNpcId推举可靠同伴,也可单干。");
            else
                hintsSb.Append(hasDiplomacyCtx
                    ? "KOL可replyToId回应/stepDownKol卸任/diplomacy结盟或权谋。"
                    : "KOL可replyToId回应同伴或stepDownKol卸任。");
            if (!string.IsNullOrWhiteSpace(legacyActionHint))
                hintsSb.Append(legacyActionHint);

            // 最后 5.0h 停机坪自发抢修与抢座窗口（通过 user.activeHints 动态注入，绝不破坏静态前缀缓存！）：
            // - KOL 领袖与解题关键人物严禁乘机，必须继续留城统筹破局；
            // - 仅普通非关键市民可在最后 5.0h 自发赶往 helipad 协作检修、加满油(100%)后抢占 8 个稀缺座位！
            if (spatialContext != null)
            {
                var ehObj = spatialContext.GetType().GetProperty("evacHub")?.GetValue(spatialContext);
                if (ehObj != null)
                {
                    bool finalWindowOpen = ehObj.GetType().GetProperty("finalWindowOpen")?.GetValue(ehObj) is true;
                    string stateStr = ehObj.GetType().GetProperty("state")?.GetValue(ehObj)?.ToString() ?? string.Empty;
                    bool operational = stateStr is "StandbyRefueling" or "ReadyBoarding" or "WarmingUp";
                    if (finalWindowOpen && operational)
                    {
                        bool canEnter = ehObj.GetType().GetProperty("canIEnterAircraft")?.GetValue(ehObj) is true;
                        bool readyToBoard = ehObj.GetType().GetProperty("readyToBoard")?.GetValue(ehObj) is true;
                        bool inspected = ehObj.GetType().GetProperty("inspected")?.GetValue(ehObj) is true;
                        string fuelStr = ehObj.GetType().GetProperty("fuel")?.GetValue(ehObj)?.ToString() ?? "35%";

                        if (!canEnter)
                        {
                            hintsSb.Append("【核心职责】你是KOL或解题关键人物，禁止前往停机坪坐直升机！请坚守城中全力协作解谜、组织掩体或守护同伴；");
                        }
                        else if (!npc.IsBoardedEvacAircraft)
                        {
                            if (!readyToBoard)
                            {
                                hintsSb.Append($"【最后5小时·停机坪抢修与抢座】城郊停机坪(helipad)仅有8座应急直升机，目前油仅{fuelStr}{(inspected ? "" : "且尚未检修")}，必须先赶去检修并加满油100%才能登机！你是普通市民，可自主决定设movePlan:{{mode:\"goto_landmark\",landmark:\"helipad\"}}自发前往抢修加油并抢座（也可留城建防空洞/北山避难）；");
                            }
                            else
                            {
                                hintsSb.Append("【最后5小时·停机坪抢座】城郊停机坪(helipad)直升机已检修完毕且油满100%！仅8个座位先到先得，你是普通市民，可设movePlan:{mode:\"goto_landmark\",landmark:\"helipad\"}赶去抢座登机（也可选择留城掩体避难）；");
                            }
                        }
                    }
                }
            }

            string userTextJson = JsonSerializer.Serialize(new
            {
                disaster = disasterName,
                disasterBrief = shortDetail,
                phase = phaseDesc,
                remainingHours = MathF.Round(remainingCountdownHours, 1),
                unaffiliatedCitizens = unaffiliatedCount,
                archiveIndex = compactArchiveIndex,
                archiveCatalog = compactArchiveIndex == null && !string.IsNullOrWhiteSpace(archiveCatalogHint) ? archiveCatalogHint : null,
                visionTarget = !string.IsNullOrWhiteSpace(sceneImageBase64) && !string.IsNullOrWhiteSpace(visionCaption) ? visionCaption : null,
                crisisBoard,
                spatial = spatialContext,
                activeKols = activeKolIntel != null && activeKolIntel.Count > 0 ? activeKolIntel : null,
                leaderCandidates = leaderCandidates != null && leaderCandidates.Count > 0 ? leaderCandidates : null,
                recentEvents = recentEvents != null && recentEvents.Count > 0 ? recentEvents : null,
                recentChats = recentChats != null && recentChats.Count > 0 ? recentChats : null,
                me = npcPayload,
                activeHints = hintsSb.ToString()
            }, CompactJsonOptions);

            string singleSysPrompt = StaticSingleStreamingSystemPrompt;
            Volatile.Write(ref _lastPromptChars, singleSysPrompt.Length + userTextJson.Length);

            bool useVision = !string.IsNullOrWhiteSpace(sceneImageBase64);
            string url = $"{ep.BaseUrl.TrimEnd('/')}/chat/completions";

            string BuildStreamPayload(bool includeImage)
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
                    new { role = "system", content = singleSysPrompt },
                    new { role = "user", content = userContent }
                };

                if (track == LLMTrack.LocalHighFreq)
                {
                    return JsonSerializer.Serialize(new
                    {
                        model = ep.Model,
                        stream = true,
                        temperature = 0.68,
                        max_tokens = 1024,
                        chat_template_kwargs = new { enable_thinking = false },
                        messages
                    }, CompactJsonOptions);
                }

                return JsonSerializer.Serialize(new
                {
                    model = ep.Model,
                    stream = true,
                    temperature = 0.68,
                    max_tokens = 900,
                    messages
                }, CompactJsonOptions);
            }

            async Task<HttpResponseMessage> SendStreamAsync(bool includeImage)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                req.Content = new StringContent(BuildStreamPayload(includeImage), Encoding.UTF8, "application/json");
                return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            }

            using var firstResp = await SendStreamAsync(useVision);
            HttpResponseMessage activeResp = firstResp;
            HttpResponseMessage? fallbackResp = null;

            if (useVision && ((int)firstResp.StatusCode is 400 or 415 or 422))
            {
                useVision = false;
                fallbackResp = await SendStreamAsync(includeImage: false);
                activeResp = fallbackResp;
            }

            try
            {
                if (!activeResp.IsSuccessStatusCode)
                {
                    Interlocked.Increment(ref _failedRequests);
                    Volatile.Write(ref _lastStatus, $"HTTP {(int)activeResp.StatusCode} 流式降级");
                    return null;
                }

                string contentType = activeResp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                string accumulatedContent;
                double ttftMs = -1;

                if (contentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase)
                    || contentType.Contains("text/plain", StringComparison.OrdinalIgnoreCase))
                {
                    accumulatedContent = await ReadSseContentAsync(
                        activeResp,
                        npc.Id,
                        onStreamPartial,
                        onFirstToken: () => { if (ttftMs < 0) ttftMs = sw.Elapsed.TotalMilliseconds; },
                        cts.Token);
                }
                else
                {
                    // 自动兼容部分返回非 SSE 或未标 event-stream 头但正文仍是 data: 的本地网关
                    string rawText = await activeResp.Content.ReadAsStringAsync(cts.Token);
                    ttftMs = sw.Elapsed.TotalMilliseconds;
                    if (rawText.TrimStart().StartsWith("data:", StringComparison.Ordinal))
                    {
                        accumulatedContent = ParseSseRawText(rawText, npc.Id, onStreamPartial);
                    }
                    else
                    {
                        accumulatedContent = ExtractMessageContentFromNonStream(rawText);
                    }
                }

                var parsed = ParseSingleDirectiveContent(accumulatedContent, npc.Id, currentSimHour);
                sw.Stop();
                double totalMs = sw.Elapsed.TotalMilliseconds;
                if (ttftMs < 0) ttftMs = totalMs;
                double genMs = Math.Max(0.0, totalMs - ttftMs);
                Volatile.Write(ref _lastLatencyMs, totalMs);
                Volatile.Write(ref _lastTtftMs, ttftMs);
                Volatile.Write(ref _lastGenMs, genMs);
                Volatile.Write(ref _lastOutputChars, accumulatedContent.Length);

                if (parsed != null)
                {
                    Interlocked.Increment(ref _succeededRequests);
                    string vTag = useVision ? "👁️看图+" : "";
                    Volatile.Write(ref _lastStatus, $"⚡流式{vTag}({ep.Model}) {totalMs / 1000.0:F1}s (首字{ttftMs / 1000.0:F1}s+生{genMs / 1000.0:F1}s)");
                    return parsed;
                }

                Interlocked.Increment(ref _failedRequests);
                Volatile.Write(ref _lastStatus, "流式JSON解析为空");
                return null;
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
            Volatile.Write(ref _lastStatus, $"流式超时({ep.Timeout.TotalMilliseconds:F0}ms)");
            return null;
        }
        catch (HttpRequestException)
        {
            sw.Stop();
            Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, track == LLMTrack.LocalHighFreq ? "本地LLM未连接" : "云端不可达");
            return null;
        }
        catch (JsonException)
        {
            sw.Stop();
            Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "流式JSON畸形");
            return null;
        }
        catch (InvalidOperationException)
        {
            sw.Stop();
            Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "端点无效");
            return null;
        }
    }

    /// <summary>
    /// 【每局原创无限灾难】：开局由本地大模型（或云端模型）自由发明 1 种或 2 种复合全新灾变，
    /// 包含灾难名、机制特征、精准死因、7 种随机空间覆盖形态、30%~100% 覆盖比例、7 维物理权重与 3D 雾色！
    /// </summary>
    public async Task<List<DynamicDisasterProfile>?> GenerateDynamicDisasterProfilesAsync(
        int seed,
        bool wantCompound,
        LLMTrack track = LLMTrack.LocalHighFreq,
        CancellationToken externalCt = default)
    {
        var ep = track == LLMTrack.LocalHighFreq ? _local : _cloud;
        if (string.IsNullOrWhiteSpace(ep.BaseUrl)) return null;
        if (track == LLMTrack.CloudHighQuality && string.IsNullOrWhiteSpace(ep.ApiKey)) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        cts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(ep.Timeout.TotalMilliseconds, 40000)));

        try
        {
            string[] domains =
            {
                "火山爆发与炽热火山灰熔岩流（毁灭烈焰+有毒硫灰+遮天蔽日）",
                "强烈大地震与地裂建筑塌陷（撕裂道路+毁车+持续强余震）",
                "超级海啸巨浪倒灌与沿岸淹没（毁灭冲击波+低洼淹没+断电断路）",
                "特大暴雨洪水内涝与溃坝（全城积水冲翻车辆+次生疫病+粮草泡毁）",
                "特大暴风雪与-55°C极寒冰封（失温冻毙+路网冰封+高耗粮）",
                "56°C极端酷热热穹顶与特大干旱（热射病+野火自燃+水源干涸与粮草腐败）",
                "全城供应链断裂大饥荒与极端缺粮危机（粮食急速消耗+社会动荡抢粮+次生冲突）",
                "高致死瘟疫与变异病毒大爆发（空气/接触传染+医疗挤兑+需研制药剂与隔离）",
                "丧尸病毒爆发与尸潮围城（感染变异+追咬扑杀+需武装防卫与防线阻断）",
                "外星舰队轨道入侵与高能光束打击（轨道轰击+电磁瘫痪+异星威胁）",
                "国家全面战争与城区密集轰炸（高爆弹冲击+建筑倒塌+需外交停火或防空掩体）",
                "核弹袭击与强放射性核尘埃沉降（核爆冲击+烈焰+致命核辐射+核冬天）",
                "F5级超级龙卷风/飓风群与高能磁暴雷云（高速风眼撕裂+球状闪电+车辆瘫痪）",
                "宇宙高能太阳风暴EMP与近地陨石雨撞击（全城电子瘫痪+天降火球冲击）",
                "工业化工泄漏/强酸雨/失控纳米灰雾/深红孢子潮（复合毒蚀与异变危机）"
            };
            var rng = new Random(seed ^ 0x5B3A79);
            int idx1 = rng.Next(domains.Length);
            int idx2 = (idx1 + 1 + rng.Next(domains.Length - 1)) % domains.Length;
            string angle1 = domains[idx1];
            string angle2 = domains[idx2];
            int count = wantCompound ? 2 : 1;

            string userJson = JsonSerializer.Serialize(new
            {
                seed,
                disasterCount = count,
                creativeDirections = wantCompound ? new[] { angle1, angle2 } : new[] { angle1 }
            }, CompactJsonOptions);

            const string sysPrompt =
                "你是3D城市灾难演化沙盒的灾害创意导演。请严格围绕给定的随机灵感方向（全面覆盖火山、地震、海啸、洪水、大雪极寒、极热干旱、缺粮饥荒、瘟疫病毒、丧尸围城、外星入侵、国家战争、核弹袭击、龙卷风、EMP、陨石等全谱系灾种，不设固定剧情，绝不千篇一律！），自由原创本局独特的城市灾难，并为其设计真实物理参数与空间覆盖范围！\n" +
                "coveragePattern必须从以下7种中自由挑选:localized(多核局部),sweeping(单向推进锋面),moving_eye(游走风暴眼),encircle(四面缩圈合围),strikes(随机天降打击),blanket(全城波峰笼罩),safe_ambush(高地逆向异变)。coverage为0.32~1.00。\n" +
                "7维物理权重[0.0~1.0]:fire(烈焰高温/核爆/火山),toxic(毒雾/酸雨/核辐射/病毒污染),kinetic(地震/海啸/洪水/轰炸/陨石冲击),thermal(极寒暴雪/酷热干旱失温),emp(电磁瘫痪/水淹断电/毁路),spoil(粮食腐败/大旱缺粮加速消耗),mutate(瘟疫/病毒/丧尸/孢子感染异变)，至少突出2~3项贴合该灾种物理本质的核心特征(0.6~0.98)。rgb为3D雾效颜色[0..1,0..1,0..1]，vfx选explosion/meteor/lightning/beam/shock/plume。\n" +
                "严格输出纯JSON:{\"disasters\":[{\"name\":\"<=12字灾变名\",\"desc\":\"<=34字机制与危害\",\"deathCause\":\"<=10字死因\",\"precursor\":\"<=26字灾前异象\",\"pattern\":\"moving_eye\",\"coverage\":0.58,\"fire\":0.1,\"toxic\":0.85,\"kinetic\":0.3,\"thermal\":0.2,\"emp\":0.1,\"spoil\":0.6,\"mutate\":0.4,\"rgb\":[0.8,0.9,0.2],\"vfx\":\"plume\"}]}";

            string payload = JsonSerializer.Serialize(new
            {
                model = ep.Model,
                temperature = 0.92,
                max_tokens = 900,
                chat_template_kwargs = track == LLMTrack.LocalHighFreq ? new { enable_thinking = false } : null,
                messages = new object[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userJson }
                }
            }, CompactJsonOptions);

            var req = new HttpRequestMessage(HttpMethod.Post, $"{ep.BaseUrl.TrimEnd('/')}/chat/completions");
            if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            string raw = await resp.Content.ReadAsStringAsync(cts.Token);
            string content = ExtractJsonObject(ExtractMessageContentFromNonStream(raw));
            if (string.IsNullOrWhiteSpace(content)) return null;

            return ParseDynamicDisastersJson(content);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static List<DynamicDisasterProfile>? ParseDynamicDisastersJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var results = new List<DynamicDisasterProfile>(2);
        if (root.TryGetProperty("disasters", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var p = ParseSingleDynamicDisasterItem(item);
                if (p != null) results.Add(p);
                if (results.Count >= 2) break;
            }
        }
        else
        {
            var single = ParseSingleDynamicDisasterItem(root);
            if (single != null) results.Add(single);
        }

        return results.Count > 0 ? results : null;
    }

    private static DynamicDisasterProfile? ParseSingleDynamicDisasterItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        string name = item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
            ? (nEl.GetString() ?? string.Empty).Trim()
            : string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (name.Length > 16) name = name[..16];

        string desc = item.TryGetProperty("desc", out var dEl) && dEl.ValueKind == JsonValueKind.String
            ? (dEl.GetString() ?? string.Empty).Trim()
            : "突发异常灾变席卷区域";
        if (desc.Length > 48) desc = desc[..48];

        string deathCause = item.TryGetProperty("deathCause", out var dcEl) && dcEl.ValueKind == JsonValueKind.String
            ? (dcEl.GetString() ?? string.Empty).Trim()
            : $"{name}遇难";
        if (deathCause.Length > 14) deathCause = deathCause[..14];

        string precursor = item.TryGetProperty("precursor", out var prEl) && prEl.ValueKind == JsonValueKind.String
            ? (prEl.GetString() ?? string.Empty).Trim()
            : $"{name}前期监测出现剧烈异常";

        string patStr = item.TryGetProperty("pattern", out var pEl) && pEl.ValueKind == JsonValueKind.String
            ? (pEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
            : string.Empty;
        var pattern = patStr switch
        {
            "sweeping" or "sweeping_front" or "front" => DisasterCoveragePattern.SweepingFront,
            "moving_eye" or "eye" or "vortex"         => DisasterCoveragePattern.MovingEye,
            "encircle" or "pincer" or "shrink"        => DisasterCoveragePattern.PincerEncirclement,
            "strikes" or "scattered" or "meteor"      => DisasterCoveragePattern.ScatteredStrikes,
            "blanket" or "citywide" or "global"       => DisasterCoveragePattern.CitywideBlanket,
            "safe_ambush" or "ambush" or "highland"   => DisasterCoveragePattern.SafeZoneAmbush,
            _                                         => DisasterCoveragePattern.LocalizedCluster
        };

        float coverage = TryGetFloat(item, "coverage", out float cv) ? Math.Clamp(cv > 1.0f ? cv / 100f : cv, 0.30f, 1.0f) : 0.60f;
        float fire = TryGetFloat(item, "fire", out float f) ? Math.Clamp(f, 0f, 1f) : 0f;
        float toxic = TryGetFloat(item, "toxic", out float t) ? Math.Clamp(t, 0f, 1f) : 0f;
        float kinetic = TryGetFloat(item, "kinetic", out float k) ? Math.Clamp(k, 0f, 1f) : 0f;
        float thermal = TryGetFloat(item, "thermal", out float th) ? Math.Clamp(th, 0f, 1f) : 0f;
        float emp = TryGetFloat(item, "emp", out float e) ? Math.Clamp(e, 0f, 1f) : 0f;
        float spoil = TryGetFloat(item, "spoil", out float sp) ? Math.Clamp(sp, 0f, 1f) : 0f;
        float mutate = TryGetFloat(item, "mutate", out float mu) ? Math.Clamp(mu, 0f, 1f) : 0f;

        // 保证至少有一个明显主导物理致伤通道（防止 AI 造出全 0 零伤害灾难）
        float maxPhys = MathF.Max(MathF.Max(fire, toxic), MathF.Max(kinetic, thermal));
        if (maxPhys < 0.35f)
            toxic = 0.72f;

        float r = 0.45f, g = 0.85f, b = 0.96f;
        if (item.TryGetProperty("rgb", out var rgbEl) && rgbEl.ValueKind == JsonValueKind.Array && rgbEl.GetArrayLength() >= 3)
        {
            if (rgbEl[0].TryGetSingle(out float rv) && rgbEl[1].TryGetSingle(out float gv) && rgbEl[2].TryGetSingle(out float bv))
            {
                if (rv > 1f || gv > 1f || bv > 1f) { rv /= 255f; gv /= 255f; bv /= 255f; }
                r = Math.Clamp(rv, 0.10f, 1.0f);
                g = Math.Clamp(gv, 0.10f, 1.0f);
                b = Math.Clamp(bv, 0.10f, 1.0f);
            }
        }

        string vfx = item.TryGetProperty("vfx", out var vfxEl) && vfxEl.ValueKind == JsonValueKind.String
            ? (vfxEl.GetString() ?? "shock").Trim().ToLowerInvariant()
            : "shock";
        if (vfx is not ("explosion" or "beam" or "shock" or "plume" or "meteor" or "lightning"))
            vfx = fire >= 0.55f ? "explosion" : (emp >= 0.6f ? "lightning" : (toxic >= 0.55f ? "plume" : "shock"));

        return new DynamicDisasterProfile
        {
            Name = name,
            Description = desc,
            DeathCauseLabel = deathCause,
            PrecursorHint = precursor,
            CoveragePattern = pattern,
            CoverageRatio = MathF.Round(coverage, 2),
            FireHeat = fire,
            ToxicBio = toxic,
            KineticShock = kinetic,
            ThermalExtreme = thermal,
            EmpDisrupt = emp,
            SupplySpoilage = spoil,
            BioMutation = mutate,
            ColorR = r,
            ColorG = g,
            ColorB = b,
            StrikeVfxStyle = vfx,
            GeneratedByLlm = true
        };
    }

    /// <summary>
    /// 开局由本地大模型动态随机生成一套「本局专属隐藏 3 步灾前化解方案」（绝不写死固定剧本！）
    /// </summary>
    public async Task<CrisisSolutionPlan?> GenerateCrisisPlanAsync(
        string disasterName,
        IReadOnlyList<string> availableOccupations,
        int seed,
        LLMTrack track = LLMTrack.LocalHighFreq,
        CancellationToken externalCt = default,
        string? disasterDetail = null,
        CrisisDifficultySpec? difficultySpec = null,
        string? residentProfileSummary = null)
    {
        var ep = track == LLMTrack.LocalHighFreq ? _local : _cloud;
        if (string.IsNullOrWhiteSpace(ep.BaseUrl)) return null;
        if (track == LLMTrack.CloudHighQuality && string.IsNullOrWhiteSpace(ep.ApiKey)) return null;

        var spec = difficultySpec ?? CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier1_LocalAnomaly);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        cts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(ep.Timeout.TotalMilliseconds, 65000)));

        try
        {
            // 按本局真实灾难机理自动匹配契合的破局方向，杜绝“海啸硬扯外交谈判”等脱离灾难本质的割裂剧情
            string combined = $"{disasterName} {disasterDetail}";
            string inspiration;
            if (combined.Contains("战", StringComparison.Ordinal) || combined.Contains("外星", StringComparison.Ordinal)
                || combined.Contains("舰队", StringComparison.Ordinal) || combined.Contains("核", StringComparison.Ordinal)
                || combined.Contains("空袭", StringComparison.Ordinal))
                inspiration = "结合城内通讯/退伍/媒体/社区代表，开展信号破译、防御干扰或紧急外交停火沟通";
            else if (combined.Contains("疫", StringComparison.Ordinal) || combined.Contains("毒", StringComparison.Ordinal)
                || combined.Contains("菌", StringComparison.Ordinal) || combined.Contains("孢子", StringComparison.Ordinal)
                || combined.Contains("丧尸", StringComparison.Ordinal) || combined.Contains("异变", StringComparison.Ordinal))
                inspiration = "结合城内医疗/药剂/疾控/物流配送居民，完成病例溯源、抑菌解毒剂配制与源头封控";
            else if (combined.Contains("火", StringComparison.Ordinal) || combined.Contains("熔岩", StringComparison.Ordinal)
                || combined.Contains("火山", StringComparison.Ordinal) || combined.Contains("热", StringComparison.Ordinal)
                || combined.Contains("旱", StringComparison.Ordinal) || combined.Contains("爆", StringComparison.Ordinal))
                inspiration = "结合城内工程/电工/交警/消防/社区居民，排查易燃源头与管网泄压、开辟防火隔离带并统一调度阻燃";
            else if (combined.Contains("海啸", StringComparison.Ordinal) || combined.Contains("洪", StringComparison.Ordinal)
                || combined.Contains("雪", StringComparison.Ordinal) || combined.Contains("寒", StringComparison.Ordinal)
                || combined.Contains("地震", StringComparison.Ordinal) || combined.Contains("风暴", StringComparison.Ordinal))
                inspiration = "结合城内工程/建筑/物业/救援/交通居民，核验地质水文或电网异常、抢修闸门/导流/供暖防线并协同布防";
            else
                inspiration = "紧扣本局灾难的真实物理机制与城中现有居民职业特长，设计从异常溯源、专业应对工具研制到全城协同阻断的 3 步闭环";

            string userJson = JsonSerializer.Serialize(new
            {
                disaster = disasterName,
                disasterMechanism = string.IsNullOrWhiteSpace(disasterDetail) ? null : disasterDetail,
                complexityTier = spec.TierLabel,
                requiredStepCount = spec.StepCount,
                requiredInitialClueCount = spec.InitialClueCount,
                requiredNoiseClueCount = spec.NoiseClueCount,
                seed,
                disasterAlignedAngle = inspiration,
                availableJobsInCity = availableOccupations.Distinct().Take(24).ToArray(),
                residentDemographicsAndTraits = string.IsNullOrWhiteSpace(residentProfileSummary) ? null : residentProfileSummary
            }, CompactJsonOptions);

            string sysPrompt =
                $"你是灾难题材社会演化沙盒的幕后世界构筑者。请【严格结合本局灾难的真实物理机制】与【城中当前实际存在的居民职业、年龄/老兵与群体特性】，原创一套『如果市民们齐心协力、在爆发前就能彻底避免灾难』的 {spec.StepCount} 步隐藏化解流程。\n" +
                "硬性自洽、贴合居民与防剧透要求：\n" +
                $"1) 深度绑定当前居民特性：每个步骤的 suggestedJobs 必须 100% 选用 availableJobsInCity 中真实存在的市民职业（严禁编造城里没有的岗位如外交部长/航天专家）；同时考虑 residentDemographicsAndTraits 中的老兵经验、青壮体力、长者社区威望与专长配合，使 3 步流程正好需要本城居民互补协作！\n" +
                $"2) 生成 {spec.InitialClueCount} 条初始碎片线索(initialClues)，每条线索的 jobKeyword 必须能精准匹配 availableJobsInCity 中的真实职业，且线索视角必须贴合该职业的日常观察（例如骑手/司机发现路网或郊外异常、医生/药剂师发现病患或试剂异常、工程师/电工发现仪表管网异常、社区书记/长者听到邻里传闻）；其中 {spec.InitialClueCount - spec.NoiseClueCount} 条为真实碎片，必须 100% 投放核心地标/物理特征/材料，但【严禁直接剧透完整解法或写“已成功阻断”】；另含 {spec.NoiseClueCount} 条缺乏交叉印证的局部误判噪点(isNoise=true)。\n" +
                $"3) 共 {spec.StepCount} 步结构：前 2 步为可独立并行推进的「源头调查/机理破解与专业工具制备」，第 {spec.StepCount} 步为须由 KOL 统一凝聚队伍完成的「全城协同阻断/应对执行」。\n" +
                "严格输出纯JSON:{\"title\":\"<=16字危机根源名\",\"secretRootCause\":\"<=45字隐藏真相\",\"steps\":[{\"stepIndex\":1,\"goalTitle\":\"<=14字\",\"secretMethod\":\"<=38字如何解决\",\"suggestedJobs\":\"仅填本城真实职业\",\"venue\":\"hospital/library/supermarket/center/any\",\"needCollab\":false,\"needTool\":false,\"needDiplomacy\":false,\"unlockClue\":\"<=34字攻克后解锁的新线索\"}],\"initialClues\":[{\"jobKeyword\":\"命中本城真实职业的2字关键词\",\"clue\":\"<=38字符合该职业日常视角的零散异常线索(禁剧透解法)\",\"isNoise\":false}]}";

            string payload = JsonSerializer.Serialize(new
            {
                model = ep.Model,
                temperature = 0.85,
                max_tokens = 1800,
                chat_template_kwargs = track == LLMTrack.LocalHighFreq ? new { enable_thinking = false } : null,
                messages = new object[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userJson }
                }
            }, CompactJsonOptions);

            var req = new HttpRequestMessage(HttpMethod.Post, $"{ep.BaseUrl.TrimEnd('/')}/chat/completions");
            if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            string raw = await resp.Content.ReadAsStringAsync(cts.Token);
            string content = ExtractJsonObject(ExtractMessageContentFromNonStream(raw));
            if (string.IsNullOrWhiteSpace(content)) return null;

            return ParseCrisisPlanJson(content, disasterName);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// 本地大模型客观裁决某位 NPC 提交的危机破解尝试（兼容旧单步重载，内部转调开放多步逻辑评审）
    /// </summary>
    public Task<CrisisEvaluationResult?> EvaluateCrisisAttemptAsync(
        CrisisSolutionPlan plan,
        CrisisStep currentStep,
        NPCAgent actor,
        string approach,
        string actorContextNote,
        LLMTrack track = LLMTrack.LocalHighFreq,
        CancellationToken externalCt = default)
        => EvaluateCrisisAttemptAsync(plan, new[] { currentStep }, actor, approach, actorContextNote, track, externalCt);

    /// <summary>
    /// 本地大模型开放物理逻辑裁判：
    /// - 解除强制线性顺序死锁：在所有当前可推进维度(evaluableSteps)中自动匹配最契合的一步并返回 matchedStepIndex；
    /// - 解除僵化唯一职业绑定：按“真实线索依据 + 物理可执行性 + 合理的相关能力/工具/协作”客观评审；
    /// - 严禁将元评语写入 unlockedClue（失败时必须 null）。
    /// </summary>
    public async Task<CrisisEvaluationResult?> EvaluateCrisisAttemptAsync(
        CrisisSolutionPlan plan,
        IReadOnlyList<CrisisStep> evaluableSteps,
        NPCAgent actor,
        string approach,
        string actorContextNote,
        LLMTrack track = LLMTrack.LocalHighFreq,
        CancellationToken externalCt = default)
    {
        if (evaluableSteps.Count == 0) return null;
        var ep = track == LLMTrack.LocalHighFreq ? _local : _cloud;
        if (string.IsNullOrWhiteSpace(ep.BaseUrl)) return null;
        if (track == LLMTrack.CloudHighQuality && string.IsNullOrWhiteSpace(ep.ApiKey)) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        cts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(ep.Timeout.TotalMilliseconds, 30000)));

        try
        {
            string userJson = JsonSerializer.Serialize(new
            {
                disaster = plan.DisasterType,
                hiddenRootCause = plan.SecretRootCause,
                evaluableSteps = evaluableSteps.Select(s => new
                {
                    stepIndex = s.StepIndex,
                    goal = s.GoalTitle,
                    referenceMethod = s.SecretMethodSummary,
                    referenceSkills = s.SuggestedProfessions,
                    needCollab = s.RequiresCollaboration,
                    needTool = s.RequiresToolOrResearch,
                    needDiplomacy = s.RequiresDiplomacy,
                    existingProgress = s.ProgressPercent
                }).ToArray(),
                actor = new
                {
                    name = actor.Name,
                    job = actor.Occupation,
                    hasTool = actor.EquippedTool?.Name,
                    isKol = actor.IsKol,
                    allied = actor.AlliedKolId.HasValue,
                    cluesKnown = actor.KnownClues.ToArray(),
                    context = actorContextNote
                },
                attemptApproach = approach
            }, CompactJsonOptions);

            const string sysPrompt =
                "你是灾难沙盒的严谨物理与逻辑裁判（绝非死板对剧本，但必须严格把关、严禁放水！）。请客观评估attemptApproach对evaluableSteps中任意一个可推进维度的实际物理/科研/外交推进效果：\n" +
                "1)允许并行乱序：若方案命中任意前序可推进步骤，在matchedStepIndex填入命中的stepIndex。\n" +
                "2)严格评审证据链与物理落地：单纯复述线索现象、空喊口号、或仅靠单人设想缺乏具体物理/实验/协作方法→必须判advanced=false,progressDelta=0；当该步existingProgress>=50时说明方向已明，若仍缺乏核心阻断剂/工具/全城同步协作机制→必须判advanced=false,progressDelta=0（严禁反复给半成品方案放水加分！）；只有首次提出有效新维度给15~25，具备完整跨线索依据且有工具/协作落地支撑才给25~35（需要多轮验证累计满100%，切忌一两次口头设想给stepCompleted=true！）。\n" +
                "3)严禁在feedback说“尚未/未能/还缺”却标stepCompleted=true；严禁元评语污染线索池：unlockedClue仅在确实攻克或产生客观物理新发现时填<=30字世界内客观事实，否则必须为null！\n" +
                "仅输出纯JSON:{\"matchedStepIndex\":1,\"advanced\":true,\"stepCompleted\":false,\"progressDelta\":25,\"feedback\":\"<=26字客观结果\",\"unlockedClue\":null}";

            string payload = JsonSerializer.Serialize(new
            {
                model = ep.Model,
                temperature = 0.25,
                max_tokens = 256,
                chat_template_kwargs = track == LLMTrack.LocalHighFreq ? new { enable_thinking = false } : null,
                messages = new object[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userJson }
                }
            }, CompactJsonOptions);

            var req = new HttpRequestMessage(HttpMethod.Post, $"{ep.BaseUrl.TrimEnd('/')}/chat/completions");
            if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            string raw = await resp.Content.ReadAsStringAsync(cts.Token);
            string content = ExtractJsonObject(ExtractMessageContentFromNonStream(raw));
            if (string.IsNullOrWhiteSpace(content)) return null;

            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            bool advanced = root.TryGetProperty("advanced", out var adv) && adv.ValueKind == JsonValueKind.True;
            bool completed = root.TryGetProperty("stepCompleted", out var cmp) && cmp.ValueKind == JsonValueKind.True;
            int delta = TryGetInt(root, "progressDelta", out int dv) ? Math.Clamp(dv, 0, 100) : (completed ? 100 : (advanced ? 35 : 0));
            int? matchedStep = TryGetInt(root, "matchedStepIndex", out int ms) ? ms : (int?)evaluableSteps[0].StepIndex;
            string feedback = root.TryGetProperty("feedback", out var fb) && fb.ValueKind == JsonValueKind.String
                ? (fb.GetString() ?? string.Empty).Trim()
                : (completed ? "关键突破达成！" : (advanced ? "方向正确，取得阶段性进展" : "未切中关键症结"));

            // 逻辑一致性护栏：若裁判评语明确指出“尚未/未能/未比对/未定位/还需/仍缺”等未完成事实，绝不允许误判为 stepCompleted=true
            if (completed && ContainsUnfinishedNegation(feedback))
            {
                completed = false;
                delta = Math.Min(delta, 45);
            }

            string? unlocked = (advanced || completed) && root.TryGetProperty("unlockedClue", out var uc) && uc.ValueKind == JsonValueKind.String
                ? (uc.GetString() ?? string.Empty).Trim()
                : null;
            if (string.IsNullOrWhiteSpace(unlocked) || !CrisisSolutionPlan.IsCleanCrisisClue(unlocked))
                unlocked = null;

            return new CrisisEvaluationResult(advanced, completed, delta, feedback, unlocked, matchedStep);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static bool ContainsUnfinishedNegation(string feedback)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return false;
        string[] negTokens = { "尚未", "未能", "未比对", "未定位", "未锁定", "还需", "仍缺", "缺乏", "不足以", "还差" };
        for (int i = 0; i < negTokens.Length; i++)
            if (feedback.Contains(negTokens[i], StringComparison.Ordinal))
                return true;
        return false;
    }

    private static async Task<string> ReadSseContentAsync(
        HttpResponseMessage resp,
        int npcId,
        Action<int, string, string>? onStreamPartial,
        Action? onFirstToken,
        CancellationToken ct)
    {
        var fullContent = new StringBuilder(512);
        string lastSpeech = string.Empty;
        string lastMono = string.Empty;
        bool firstSeen = false;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            string data = line.Length > 5 ? line[5..].Trim() : string.Empty;
            if (string.IsNullOrEmpty(data) || data == "[DONE]") break;

            if (TryExtractSseDeltaContent(data, out string delta) && !string.IsNullOrEmpty(delta))
            {
                if (!firstSeen)
                {
                    firstSeen = true;
                    onFirstToken?.Invoke();
                }
                fullContent.Append(delta);
                if (onStreamPartial != null)
                {
                    string snapshot = fullContent.ToString();
                    string mono = TryExtractPartialJsonField(snapshot, "monologue");
                    string speech = TryExtractPartialJsonField(snapshot, "speech");
                    if (mono != lastMono || speech != lastSpeech)
                    {
                        lastMono = mono;
                        lastSpeech = speech;
                        onStreamPartial(npcId, mono, speech);
                    }
                }
            }
        }

        return fullContent.ToString();
    }

    public static string ParseSseRawText(string rawSseText, int npcId, Action<int, string, string>? onStreamPartial)
    {
        var sb = new StringBuilder(512);
        string lastSpeech = string.Empty, lastMono = string.Empty;
        using var sr = new StringReader(rawSseText);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line.Length > 5 ? line[5..].Trim() : string.Empty;
            if (string.IsNullOrEmpty(data) || data == "[DONE]") break;
            if (TryExtractSseDeltaContent(data, out string delta) && !string.IsNullOrEmpty(delta))
            {
                sb.Append(delta);
                if (onStreamPartial != null)
                {
                    string snap = sb.ToString();
                    string mono = TryExtractPartialJsonField(snap, "monologue");
                    string speech = TryExtractPartialJsonField(snap, "speech");
                    if (mono != lastMono || speech != lastSpeech)
                    {
                        lastMono = mono;
                        lastSpeech = speech;
                        onStreamPartial(npcId, mono, speech);
                    }
                }
            }
        }
        return sb.ToString();
    }

    private static bool TryExtractSseDeltaContent(string dataJson, out string delta)
    {
        delta = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return false;
            var first = choices[0];
            if (first.TryGetProperty("delta", out var deltaEl)
                && deltaEl.TryGetProperty("content", out var contentEl)
                && contentEl.ValueKind == JsonValueKind.String)
            {
                delta = contentEl.GetString() ?? string.Empty;
                return true;
            }
            if (first.TryGetProperty("message", out var msgEl)
                && msgEl.TryGetProperty("content", out var mContent)
                && mContent.ValueKind == JsonValueKind.String)
            {
                delta = mContent.GetString() ?? string.Empty;
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }

    /// <summary>
    /// 流式半截 JSON 增量字段抽取器：即使 JSON 尚未闭合，也能逐字提取已生成的 monologue / speech 供实时打字机展示
    /// </summary>
    public static string TryExtractPartialJsonField(string partialJson, string fieldName)
    {
        string key = $"\"{fieldName}\"";
        int keyIdx = partialJson.IndexOf(key, StringComparison.Ordinal);
        if (keyIdx < 0) return string.Empty;

        int colonIdx = partialJson.IndexOf(':', keyIdx + key.Length);
        if (colonIdx < 0) return string.Empty;

        int quoteStart = -1;
        for (int i = colonIdx + 1; i < partialJson.Length; i++)
        {
            char c = partialJson[i];
            if (char.IsWhiteSpace(c)) continue;
            if (c == '"') { quoteStart = i + 1; break; }
            return string.Empty;
        }
        if (quoteStart < 0 || quoteStart >= partialJson.Length) return string.Empty;

        var sb = new StringBuilder(64);
        bool escaped = false;
        for (int i = quoteStart; i < partialJson.Length; i++)
        {
            char c = partialJson[i];
            if (escaped)
            {
                sb.Append(c switch { 'n' => ' ', 'r' => ' ', 't' => ' ', '"' => '"', '\\' => '\\', _ => c });
                escaped = false;
                continue;
            }
            if (c == '\\') { escaped = true; continue; }
            if (c == '"') break;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string ExtractMessageContentFromNonStream(string rawResponse)
    {
        using var outerDoc = JsonDocument.Parse(rawResponse);
        if (!outerDoc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            return string.Empty;
        if (!choices[0].TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var contentElem))
            return string.Empty;
        return contentElem.GetString() ?? string.Empty;
    }

    public static LLMDirective? ParseSingleDirectiveContent(string contentText, int fallbackNpcId, float currentSimHour)
    {
        string json = ExtractJsonObject(contentText);
        if (string.IsNullOrEmpty(json)) return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // 兼容直接返回单个对象 {...} 或包裹在 {"decisions":[{...}]} 中
        JsonElement item = root;
        if (root.TryGetProperty("decisions", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            item = arr[0];

        return ParseDirectiveItem(item, fallbackNpcId, currentSimHour, out _);
    }

    private static CrisisSolutionPlan? ParseCrisisPlanJson(string json, string disasterName)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string title = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? string.Empty).Trim() : string.Empty;
        string cause = root.TryGetProperty("secretRootCause", out var cEl) && cEl.ValueKind == JsonValueKind.String ? (cEl.GetString() ?? string.Empty).Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(title)) return null;

        var steps = new List<CrisisStep>(4);
        if (root.TryGetProperty("steps", out var stepsArr) && stepsArr.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var s in stepsArr.EnumerateArray())
            {
                string goal = s.TryGetProperty("goalTitle", out var gEl) && gEl.ValueKind == JsonValueKind.String ? (gEl.GetString() ?? string.Empty).Trim() : string.Empty;
                string method = s.TryGetProperty("secretMethod", out var mEl) && mEl.ValueKind == JsonValueKind.String ? (mEl.GetString() ?? string.Empty).Trim() : string.Empty;
                if (string.IsNullOrWhiteSpace(goal)) continue;

                steps.Add(new CrisisStep
                {
                    StepIndex = idx++,
                    GoalTitle = goal.Length > 18 ? goal[..18] : goal,
                    SecretMethodSummary = method,
                    SuggestedProfessions = s.TryGetProperty("suggestedJobs", out var jEl) && jEl.ValueKind == JsonValueKind.String ? (jEl.GetString() ?? string.Empty).Trim() : "专业人员",
                    VenueHint = s.TryGetProperty("venue", out var vEl) && vEl.ValueKind == JsonValueKind.String ? (vEl.GetString() ?? "any").Trim().ToLowerInvariant() : "any",
                    RequiresCollaboration = s.TryGetProperty("needCollab", out var nc) && nc.ValueKind == JsonValueKind.True,
                    RequiresToolOrResearch = s.TryGetProperty("needTool", out var nt) && nt.ValueKind == JsonValueKind.True,
                    RequiresDiplomacy = s.TryGetProperty("needDiplomacy", out var nd) && nd.ValueKind == JsonValueKind.True,
                    UnlockClueOnComplete = s.TryGetProperty("unlockClue", out var uc) && uc.ValueKind == JsonValueKind.String ? (uc.GetString() ?? string.Empty).Trim() : "取得关键突破，可推进下一步合作！"
                });
                if (steps.Count >= 6) break;
            }
        }
        if (steps.Count < 2) return null;

        var clues = new List<InitialCrisisClue>(18);
        if (root.TryGetProperty("initialClues", out var clueArr) && clueArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var cl in clueArr.EnumerateArray())
            {
                string kw = cl.TryGetProperty("jobKeyword", out var kwEl) && kwEl.ValueKind == JsonValueKind.String ? (kwEl.GetString() ?? string.Empty).Trim() : string.Empty;
                string txt = cl.TryGetProperty("clue", out var txtEl) && txtEl.ValueKind == JsonValueKind.String ? (txtEl.GetString() ?? string.Empty).Trim() : string.Empty;
                bool isNoise = cl.TryGetProperty("isNoise", out var nEl) && nEl.ValueKind == JsonValueKind.True;
                if (!string.IsNullOrWhiteSpace(txt))
                    clues.Add(new InitialCrisisClue(kw, txt, isNoise));
                if (clues.Count >= 18) break;
            }
        }

        return new CrisisSolutionPlan
        {
            Title = title.Length > 20 ? title[..20] : title,
            SecretRootCause = cause,
            DisasterType = disasterName,
            GeneratedByLlm = true,
            Steps = steps,
            InitialClues = clues
        };
    }

    /// <summary>
    /// 强容错 OpenAI chat/completions 响应解析（兼容小模型包裹 Markdown 代码块与字段缺省）
    /// </summary>
    public static void ParseCompletionJson(string rawResponse, float currentSimHour, Dictionary<int, LLMDirective> output)
    {
        string content = ExtractJsonObject(ExtractMessageContentFromNonStream(rawResponse));
        if (string.IsNullOrEmpty(content)) return;

        using var innerDoc = JsonDocument.Parse(content);
        if (!innerDoc.RootElement.TryGetProperty("decisions", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in arr.EnumerateArray())
        {
            var dir = ParseDirectiveItem(item, fallbackId: -1, currentSimHour, out int parsedId);
            if (dir != null && parsedId >= 0)
                output[parsedId] = dir;
        }
    }

    private static LLMDirective? ParseDirectiveItem(JsonElement item, int fallbackId, float currentSimHour, out int resolvedId)
    {
        if (!TryGetInt(item, "id", out resolvedId))
        {
            if (fallbackId < 0) return null;
            resolvedId = fallbackId;
        }
        int id = resolvedId;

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

                    // 兼容大模型输出 1~5 分制打分：先按最大值等比缩放到 [0,1] 保留真实主次权重，再做语义物理校验与总量钳位 <= 1.8
                    float peak = MathF.Max(fire, MathF.Max(med, MathF.Max(combat, MathF.Max(shield, mob))));
                    if (peak > 1.0f)
                    {
                        float invPeak = 1.0f / peak;
                        fire *= invPeak; med *= invPeak; combat *= invPeak; shield *= invPeak; mob *= invPeak;
                    }

                    AlignCraftedToolPhysicsBySemantics(tName, tDesc, ref fire, ref med, ref combat, ref shield, ref mob);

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

            // 解析 AI 自主行走路线规划（movePlan）
            AutonomousMovePlan? movePlan = null;
            if (item.TryGetProperty("movePlan", out var mp) && mp.ValueKind == JsonValueKind.Object)
            {
                string modeStr = mp.TryGetProperty("mode", out var mdEl) && mdEl.ValueKind == JsonValueKind.String
                    ? (mdEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                    : string.Empty;
                MoveMode mode = modeStr switch
                {
                    "goto_npc"      => MoveMode.GotoNpc,
                    "goto_point"    => MoveMode.GotoPoint,
                    "goto_landmark" => MoveMode.GotoLandmark,
                    "patrol_crowd"  => MoveMode.PatrolCrowd,
                    "hold"          => MoveMode.Hold,
                    "evade"         => MoveMode.Evade,
                    _               => MoveMode.None
                };

                string styleStr = mp.TryGetProperty("style", out var syEl) && syEl.ValueKind == JsonValueKind.String
                    ? (syEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                    : string.Empty;
                RouteStyle style = styleStr switch
                {
                    "shortcut_offroad" => RouteStyle.ShortcutOffroad,
                    "detour_safe"      => RouteStyle.DetourSafe,
                    _                  => RouteStyle.RoadOrderly
                };

                int? targetNpc = TryGetInt(mp, "targetNpcId", out int tnId) && tnId >= 0 && tnId != id ? tnId : null;
                float? tx = null, tz = null;
                if (mp.TryGetProperty("targetPos", out var posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() >= 2)
                {
                    if (posEl[0].TryGetSingle(out float px) && posEl[1].TryGetSingle(out float pz))
                    {
                        tx = px;
                        tz = pz;
                    }
                }
                string landmark = mp.TryGetProperty("landmark", out var lmEl) && lmEl.ValueKind == JsonValueKind.String
                    ? (lmEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                    : string.Empty;
                string moveReason = mp.TryGetProperty("reason", out var mrEl) && mrEl.ValueKind == JsonValueKind.String
                    ? (mrEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;

                if (mode != MoveMode.None)
                {
                    movePlan = new AutonomousMovePlan
                    {
                        Mode = mode,
                        TargetNpcId = targetNpc,
                        TargetX = tx,
                        TargetZ = tz,
                        Landmark = landmark,
                        Style = style,
                        Reason = moveReason
                    };
                    if (string.IsNullOrWhiteSpace(targetIntent) && !string.IsNullOrWhiteSpace(landmark))
                        targetIntent = landmark;
                }
            }

            // 解析 AI 主动分享的线索碎片与灾前危机化解尝试（shareClue / crisisAction）
            string sharedClue = item.TryGetProperty("shareClue", out var scEl) && scEl.ValueKind == JsonValueKind.String
                ? (scEl.GetString() ?? string.Empty).Trim()
                : string.Empty;

            CrisisAttemptOrder? crisisAction = null;
            if (item.TryGetProperty("crisisAction", out var caObj) && caObj.ValueKind == JsonValueKind.Object)
            {
                string approach = caObj.TryGetProperty("approach", out var apEl) && apEl.ValueKind == JsonValueKind.String
                    ? (apEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(approach))
                {
                    int? partner = TryGetInt(caObj, "partnerNpcId", out int pId) && pId >= 0 && pId != id ? pId : null;
                    crisisAction = new CrisisAttemptOrder(approach, partner, string.IsNullOrWhiteSpace(sharedClue) ? null : sharedClue);
                }
            }

            // 解析 AI 自主选卷借阅、消化个人学习心得与主动传授同伴（studyCaseId / studyInsight / teachNpcId）
            string studyCaseId = item.TryGetProperty("studyCaseId", out var sciEl) && sciEl.ValueKind == JsonValueKind.String
                ? (sciEl.GetString() ?? string.Empty).Trim().ToUpperInvariant()
                : string.Empty;
            if (studyCaseId.Length > 12) studyCaseId = studyCaseId[..12];

            string studyInsight = item.TryGetProperty("studyInsight", out var siEl) && siEl.ValueKind == JsonValueKind.String
                ? (siEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            if (studyInsight.Length > 36) studyInsight = studyInsight[..36];

            int? teachTargetNpcId = TryGetInt(item, "teachNpcId", out int teachId) && teachId >= 0 && teachId != id
                ? teachId
                : null;

            int? endorseLeaderNpcId = TryGetInt(item, "endorseNpcId", out int endId) && endId >= 0 && endId != id
                ? endId
                : null;

            bool wantStepDownKol = item.TryGetProperty("stepDownKol", out var sdEl) && sdEl.ValueKind == JsonValueKind.True;

            // 解析 AI 自主互助施救 / 危难求助动作（aidAction）
            NpcAidOrder? aidOrder = null;
            if (item.TryGetProperty("aidAction", out var aidEl) && aidEl.ValueKind == JsonValueKind.Object)
            {
                string aType = aidEl.TryGetProperty("type", out var atEl) && atEl.ValueKind == JsonValueKind.String
                    ? (atEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(aType) && aType != "none")
                {
                    int? aTarget = TryGetInt(aidEl, "targetId", out int tid) && tid >= 0 ? tid : null;
                    string aNote = aidEl.TryGetProperty("note", out var anEl) && anEl.ValueKind == JsonValueKind.String
                        ? (anEl.GetString() ?? string.Empty).Trim()
                        : string.Empty;
                    if (aNote.Length > 28) aNote = aNote[..28];
                    aidOrder = new NpcAidOrder(aType, aTarget, aNote);
                }
            }

            // 解析 AI 自主防空洞/庇护所建造、入驻、加固与存粮动作（shelterAction）
            ShelterActionOrder? shelterOrder = null;
            if (item.TryGetProperty("shelterAction", out var shEl) && shEl.ValueKind == JsonValueKind.Object)
            {
                string sType = shEl.TryGetProperty("type", out var stEl2) && stEl2.ValueKind == JsonValueKind.String
                    ? (stEl2.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(sType) && sType != "none")
                {
                    string? sName = shEl.TryGetProperty("name", out var snEl) && snEl.ValueKind == JsonValueKind.String
                        ? (snEl.GetString() ?? string.Empty).Trim()
                        : null;
                    string? sKindStr = shEl.TryGetProperty("kind", out var skEl) && skEl.ValueKind == JsonValueKind.String
                        ? skEl.GetString()
                        : null;
                    int? sId = TryGetInt(shEl, "shelterId", out int sidVal) && sidVal >= 0 ? sidVal : null;
                    float sFood = TryGetFloat(shEl, "foodDays", out float sfVal) ? Math.Clamp(sfVal, 0f, 5f) : 1.0f;
                    shelterOrder = new ShelterActionOrder(sType, sName, BuiltShelter.ParseKind(sKindStr), sId, sFood);
                }
            }

            // 解析绝境 NPC 自主发起的物理留痕指令（legacyAction）
            LegacyActionOrder? legacyOrder = null;
            if (item.TryGetProperty("legacyAction", out var legEl) && legEl.ValueKind == JsonValueKind.Object)
            {
                string cTypeStr = legEl.TryGetProperty("carrierType", out var ctEl) && ctEl.ValueKind == JsonValueKind.String
                    ? (ctEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                    : string.Empty;
                string legMsg = legEl.TryGetProperty("message", out var lmEl) && lmEl.ValueKind == JsonValueKind.String
                    ? (lmEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(cTypeStr) && !string.IsNullOrWhiteSpace(legMsg))
                {
                    if (legMsg.Length > 120) legMsg = legMsg[..120];
                    RelicCarrierType? parsedCarrier = cTypeStr switch
                    {
                        "shelter_capsule" => RelicCarrierType.ShelterCapsule,
                        "radio_beacon" => RelicCarrierType.RadioBeacon,
                        "entrusted_note" => RelicCarrierType.EntrustedNote,
                        "site_inscription" => RelicCarrierType.SiteInscription,
                        _ => null
                    };
                    if (parsedCarrier.HasValue)
                    {
                        int? entrustId = TryGetInt(legEl, "targetNpcId", out int etid) && etid >= 0 && etid != id ? etid : null;
                        legacyOrder = new LegacyActionOrder(parsedCarrier.Value, legMsg, entrustId);
                    }
                }
            }

            return new LLMDirective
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
                VisualObservation = visualNote,
                MovePlan = movePlan,
                CrisisAction = crisisAction,
                SharedClue = sharedClue,
                RequestedStudyCaseCode = studyCaseId,
                StudyInsight = studyInsight,
                TeachTargetNpcId = teachTargetNpcId,
                EndorseLeaderNpcId = endorseLeaderNpcId,
                WantStepDownKol = wantStepDownKol,
                AidOrder = aidOrder,
                ShelterOrder = shelterOrder,
                LegacyOrder = legacyOrder
            };
    }

    /// <summary>
    /// 修正大模型在 craftTool 打分中的常见物理维度误填（例如将“简易滤毒面罩/湿布口罩”主权重误填到防爆 shield 而 medical=0，
    /// 导致毒雾/孢子/粉尘灾难中实战 0 次触发的分类 Bug），忠实还原工具本应具备的物理属性。
    /// </summary>
    public static void AlignCraftedToolPhysicsBySemantics(
        string name,
        string desc,
        ref float fire,
        ref float med,
        ref float combat,
        ref float shield,
        ref float mob)
    {
        string combined = $"{name} {desc}";
        if (string.IsNullOrWhiteSpace(combined)) return;

        bool isBioMedTool = ContainsAny(combined,
            "滤毒", "防毒", "防尘", "口罩", "面罩", "呼吸器", "滤芯", "急救", "药", "医疗", "血清", "解毒", "消毒", "抑菌", "止血", "防孢子");
        if (isBioMedTool && med < 0.45f && shield > med)
        {
            // 防毒呼吸类装备误填到防爆盾：将主权重转正至医疗防毒，保留少量物理遮挡副属性
            med = MathF.Max(med, MathF.Max(shield, 0.65f));
            shield *= 0.25f;
            return;
        }

        bool isFireTool = ContainsAny(combined, "灭火", "阻燃", "防火", "湿毯", "消防", "隔热");
        if (isFireTool && fire < 0.45f && shield > fire)
        {
            fire = MathF.Max(fire, MathF.Max(shield, 0.65f));
            shield *= 0.30f;
            return;
        }

        bool isMobilityTool = ContainsAny(combined, "加油", "燃油", "油桶", "破门", "破障", "绳梯", "滑索", "充电", "撬棍", "开路");
        if (isMobilityTool && mob < 0.35f && (combat > 0.45f || shield > 0.45f))
        {
            mob = MathF.Max(mob, 0.55f);
        }
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        for (int i = 0; i < keywords.Length; i++)
            if (text.Contains(keywords[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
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
