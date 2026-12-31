using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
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
    /// <summary>
    /// 可选多 API Key 列表（用于云端轮询与 429/503/超时秒切容灾）；留空时自动回退至 ApiKey
    /// </summary>
    public IReadOnlyList<string>? ApiKeys { get; init; }
    public string Model { get; init; } = "qwen2.5:3b";
    /// <summary>
    /// 可选备选热备模型池（配合 LLM_CLOUD_MODELS）；主力连续故障时自动轮转
    /// </summary>
    public IReadOnlyList<string>? FallbackModels { get; init; }
    /// <summary>
    /// 单 Key 每分钟最大请求数（0 = 自动判定：nvidia.com 默认 32 RPM，其余不限速）
    /// </summary>
    public int MaxRpmPerKey { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMilliseconds(2500);

    public IReadOnlyList<string> ResolveApiKeys()
    {
        var keys = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (ApiKeys != null)
        {
            for (int i = 0; i < ApiKeys.Count; i++)
            {
                string k = (ApiKeys[i] ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(k) && seen.Add(k)) keys.Add(k);
            }
        }
        if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            foreach (string k in CloudApiKeyRing.ParseDelimitedValues(ApiKey))
                if (seen.Add(k)) keys.Add(k);
        }
        return keys;
    }

    public IReadOnlyList<string> ResolveModels()
    {
        var models = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Model))
        {
            string m = Model.Trim();
            if (seen.Add(m)) models.Add(m);
        }
        if (FallbackModels != null)
        {
            for (int i = 0; i < FallbackModels.Count; i++)
            {
                string m = (FallbackModels[i] ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(m) && seen.Add(m)) models.Add(m);
            }
        }
        return models;
    }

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
        var allKeys = CloudApiKeyRing.ParseDelimitedValues(
            Environment.GetEnvironmentVariable("LLM_CLOUD_API_KEYS"),
            Environment.GetEnvironmentVariable("LLM_CLOUD_API_KEY"),
            Environment.GetEnvironmentVariable("GEMINI_API_KEY"));

        string primaryKey = allKeys.Count > 0 ? allKeys[0] : string.Empty;

        string defaultBase = "https://generativelanguage.googleapis.com/v1beta/openai";
        string baseUrl = Environment.GetEnvironmentVariable("LLM_CLOUD_BASE_URL") ?? defaultBase;

        var envModels = CloudApiKeyRing.ParseDelimitedValues(
            modelOverride,
            Environment.GetEnvironmentVariable("LLM_CLOUD_MODEL"),
            Environment.GetEnvironmentVariable("LLM_CLOUD_MODELS"));
        string primaryModel = envModels.Count > 0 ? envModels[0] : "gemini-3.5-flash-lite";
        var fallbacks = envModels.Count > 1 ? envModels.Skip(1).ToList() : new List<string>();

        int maxRpmPerKey = 0;
        if (int.TryParse(Environment.GetEnvironmentVariable("LLM_CLOUD_MAX_RPM_PER_KEY"), out int envRpm) && envRpm > 0)
            maxRpmPerKey = Math.Clamp(envRpm, 1, 120);

        int resolvedTimeout = timeoutMs ?? (int.TryParse(Environment.GetEnvironmentVariable("LLM_CLOUD_TIMEOUT_MS"), out int envMs) ? envMs : 15000);

        return new LLMTrackEndpoint
        {
            BaseUrl = baseUrl,
            ApiKey = primaryKey,
            ApiKeys = allKeys,
            Model = primaryModel,
            FallbackModels = fallbacks,
            MaxRpmPerKey = maxRpmPerKey,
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
    /// <summary>
    /// 按 NPC 的年龄、职业与性格数值动态生成鲜活口吻指导，打破全员说同一种“客服/公务员”套话的毛病
    /// </summary>
    public static string BuildNpcVoiceStyle(NPCAgent npc)
    {
        if (!string.IsNullOrWhiteSpace(npc.TorchVoiceStyle))
            return npc.TorchVoiceStyle;

        string traitTone = npc.Traits.Skepticism >= 0.65f
            ? "多疑嘴硬、爱泼冷水反驳"
            : npc.Traits.Altruism <= 0.32f
                ? "精明现实、先算自己得失不爱吃亏"
                : npc.Traits.Altruism >= 0.72f
                    ? "热心操心、说话带点关照"
                    : npc.Traits.RiskAversion >= 0.72f
                        ? "胆小焦虑、老惦记安危和退路"
                        : npc.Traits.Resilience >= 0.72f && npc.Traits.RiskAversion < 0.45f
                            ? "沉稳干脆、接地气不废话"
                            : "随性直白、有自己小情绪";

        string ageTone = npc.Age < 18
            ? "少年口语、直来直去"
            : npc.Age >= 58
                ? "长者口吻、爱提生活经验"
                : (npc.Occupation.Contains("博主", StringComparison.Ordinal) || npc.Occupation.Contains("记者", StringComparison.Ordinal))
                    ? "像现场喊话或吐槽爆点"
                    : (npc.Occupation.Contains("老板", StringComparison.Ordinal) || npc.Occupation.Contains("摊", StringComparison.Ordinal) || npc.Occupation.Contains("司机", StringComparison.Ordinal))
                        ? "市井接地气、烟火气重"
                        : "贴合自身日常职业习惯";

        return $"{ageTone}；性格偏「{traitTone}」；说人话禁打官腔";
    }

    private static string? BuildAvoidRepeatHint(NPCAgent npc, string? extraHint = null)
    {
        if (!string.IsNullOrWhiteSpace(extraHint)) return extraHint;
        var lastThoughts = new List<string>(2);
        for (int i = 0; i < npc.Memories.Count && lastThoughts.Count < 2; i++)
        {
            string s = npc.Memories[i].Summary;
            if (!s.StartsWith("[思考]", StringComparison.Ordinal)) continue;
            string clean = s[4..].Trim();
            if (clean.Length > 20) clean = clean[..20];
            if (!string.IsNullOrWhiteSpace(clean)) lastThoughts.Add(clean);
        }
        if (lastThoughts.Count == 0) return null;
        return $"别重复你刚想过的「{string.Join(" / ", lastThoughts)}」，换新角度说话";
    }

    /// <summary>
    /// 灾前危机行动分层引导纯函数（仅作用于动态 user JSON activeHints，零改动静态 System Prompt）：
    /// - 开局（约 25% 骨干）：高利他（&gt;=0.58）/ 专业对口 / 手持 &gt;=2 条线索；
    /// - 中后期滚动转化（约 45%）：进入 T&lt;=14h 外围前兆、全城出现正式 KOL 或已攻克 &gt;=2 步时，
    ///   将摇摆中间派（中等利他度 &gt;=0.42 或已加入 KOL 阵营者）也纳入实操提示范围；
    /// - 低利他（&lt;0.42 且非专业/未入团队）、高怀疑独行侠与内奸始终保持 100% 自由自私求生。
    /// </summary>
    public static bool ShouldReceiveCrisisActionHint(
        NPCAgent npc,
        bool isSpecialist,
        float remainingHours,
        bool hasFormalKol,
        int solvedStepsCount)
    {
        // 第一层：核心骨干（开局即具备主动破局意识）
        if (npc.Traits.Altruism >= 0.58f || isSpecialist || npc.KnownClues.Count >= 2)
            return true;

        // 第二层：动态危机转化（局势升级时唤醒摇摆中间派，绝不强制低利他独行者）
        bool escalationTriggered = remainingHours <= 14.0f || hasFormalKol || solvedStepsCount >= 2;
        if (escalationTriggered && (npc.Traits.Altruism >= 0.42f || npc.FollowingKolId.HasValue))
            return true;

        return false;
    }

    public static int ParseSolvedStepsFromBoard(object? crisisBoard)
    {
        if (crisisBoard == null) return 0;
        string? raw = crisisBoard.GetType().GetProperty("solvedSteps")?.GetValue(crisisBoard)?.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        int slash = raw.IndexOf('/');
        string left = slash > 0 ? raw[..slash].Trim() : raw.Trim();
        return int.TryParse(left, out int val) ? Math.Max(0, val) : 0;
    }

    // 主思考采样参数：兼顾活人感多样性与低 JSON 畸形率（取消 frequency_penalty 防破坏 JSON 键名与括号标点）
    public const double MainThoughtTemperature = 0.76;
    public const double MainThoughtPresencePenalty = 0.20;
    public const double MainThoughtFrequencyPenalty = 0.0;
    public const double CrisisEvalTemperature = 0.15;

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // 关键：禁用默认把所有中文转义成 \uXXXX，避免内层 userTextJson 变成字面 \u 乱码导致 Token 暴涨 3 倍且削弱中文理解！
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Func<DateTimeOffset> _cloudUtcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly ConcurrentDictionary<string, byte> _cloudThinkingParamRejectedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _cloudPenaltyRejectedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _cloudStreamOptionsRejectedModels = new(StringComparer.OrdinalIgnoreCase);
    private int _localPenaltyRejected;
    private int _localStreamOptionsRejected;
    private LLMTrackEndpoint _local;
    private LLMTrackEndpoint _cloud;
    private CloudApiKeyRing _cloudKeyRing;

    private int _totalRequests;
    private int _succeededRequests;
    private int _timedOutRequests;
    private int _failedRequests;
    private int _malformedJsonRequests;
    // 本地 llama.cpp / Strata 多槽隔离探测状态：0=未探测, 1=探测中, 2=多槽可用(>=2), -1=单槽或不支持
    private int _localSlotProbeState;
    private int _localCacheHintsRejected;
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
    public int MalformedJsonRequests => Volatile.Read(ref _malformedJsonRequests);
    public double LastLatencyMs => Volatile.Read(ref _lastLatencyMs);
    public double LastTtftMs => Volatile.Read(ref _lastTtftMs);
    public double LastGenMs => Volatile.Read(ref _lastGenMs);
    public int LastPromptChars => Volatile.Read(ref _lastPromptChars);
    public int LastOutputChars => Volatile.Read(ref _lastOutputChars);
    public string LastStatus => Volatile.Read(ref _lastStatus);
    public CloudApiKeyRing CloudKeyRing => _cloudKeyRing;
    public string CloudKeyRingSummary => _cloudKeyRing.GetSafeStatusSummary();
    public string ActiveCloudModel => _cloudKeyRing.ActiveModel;

    /// <summary>
    /// 字节级 100% 静态固定的单人流式 System Prompt（整局永不变化，最大化命中本地 Strata/Ollama/llama.cpp KV Prefix Cache，将 Prefill 耗时压至最低！）
    /// 所有随 NPC 与阶段变化的可选指令提示统一移入 user JSON 的 activeHints 字段。
    /// </summary>
    public const string StaticSingleStreamingSystemPrompt =
        "你是灾难沙盒中一名有血有肉、完全自主的AI居民(零外部剧本)。请完全忠于你的job、me.body(性别/年龄/体型/体能)、traits性格数值、persona、当前处境与myClues去独立思考——你可以挺身组织救城，也可以趁早去超市囤粮、质疑造谣或冷眼旁观、抢地堡或停机坪、拉帮结派、嘴硬拌嘴，绝不必人人都喊“一起合作”！\n" +
        "表达要求：说话与内心想法必须鲜活口语化、贴合本人年龄/职业/性格脾气，严禁复读recentChats里别人刚说过的句式或套话，严禁把所有话都写成“XX异常需XX核对能否合作”。\n" +
        "严格仅输出单个纯JSON对象。\n" +
        "1)必写:id,monologue(<=36字真实内心想法),speech(<=28字符合本人性格的口语喊话/吐槽/争辩/表态),chosenAction(LiveNormally/Evacuate/HoardSupplies/FortifyShelter/HelpOthers/LootSupplies/FleeDanger),followKolId(非KOL加入/续跟activeKols填其id,单干或脱离填-1;KOL填-1),sticker(fire_panic/salute_rally/skeptic_eye/angry_fight/craft_idea/medic_heart/hungry_cry/ally_shake/knife_betray/car_go/sos_help/skull_danger),movePlan:{mode(goto_npc/goto_point/goto_landmark/patrol_crowd/hold/evade),targetNpcId,targetPos([x,z]),landmark(hospital/library/supermarket/north_camp/helipad/center/south_gate/east_suburb/west_suburb),style(road_orderly/shortcut_offroad/detour_safe),reason(<=14字)}。persona为空时补<=20字带个性与弱点人格。\n" +
        "2)可选字段(按需使用):crisisAction:{approach(<=36字具体排查/实验/干扰/中和/和谈方案),partnerNpcId};shareClue;replyToId;shelterAction:{type(build/enter/reinforce/stock_food),name,kind(bunker/bio/thermal/firebreak),shelterId,foodDays};craftTool:{name,desc,fire,medical,combat,shield,mobility};aidAction:{type(beg_help/heal/share_food/rescue/calm/share_tool),targetId,note};studyCaseId;studyInsight(<=30字客观通用规律);teachNpcId;becomeKol;doctrineName;manifesto;endorseNpcId;stepDownKol;diplomacy:{action(ally/smear/steal_supplies/lure_hazard/backstab),targetId,reason};legacyAction:{carrierType(shelter_capsule/radio_beacon/entrusted_note/site_inscription),message(<=120字自由内容,执行会暂停移动逃生并耗体力),targetNpcId};accuseNpcId;accuseReason(<=20字公开质询理由);sabotageAction:{type(poison_clue/sabotage_progress/damage_tool/sabotage_helipad/ignite_distraction),targetNpcId,fakeClue,reason}。若你因职业判断、责任心或为了自救决定实际动手排查异象、破译弱点、研制驱离装备或协同布防，请务必把具体实操步骤填入crisisAction字段(不要只写在speech嘴上)；若你选择观望、囤粮、逃跑或争吵，则将crisisAction留空。\n" +
        "JSON结构占位(内容须完全按你本人性格原创,严禁照抄):{\"id\":<int>,\"monologue\":\"<真实念头>\",\"speech\":\"<个人口语>\",\"chosenAction\":\"<枚举>\",\"followKolId\":-1,\"sticker\":\"<枚举>\",\"movePlan\":{\"mode\":\"<枚举>\",\"targetNpcId\":null,\"landmark\":\"<可选地标>\",\"style\":\"<枚举>\",\"reason\":\"<简短原因>\"},\"crisisAction\":{\"approach\":\"<若决定动手破局则填实操步骤,否则省略>\",\"partnerNpcId\":null}}";

    public DualTrackLLMClient(
        LLMTrackEndpoint? local = null,
        LLMTrackEndpoint? cloud = null,
        HttpMessageHandler? messageHandler = null,
        Func<DateTimeOffset>? cloudUtcNowProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsyncProvider = null)
    {
        _local = local ?? LLMTrackEndpoint.CreateLocalOllama();
        _cloud = cloud ?? LLMTrackEndpoint.CreateCloudFromEnvironment();
        _cloudUtcNow = cloudUtcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayAsyncProvider ?? ((span, ct) => Task.Delay(span, ct));
        _cloudKeyRing = BuildCloudKeyRing(_cloud);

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

    private CloudApiKeyRing BuildCloudKeyRing(LLMTrackEndpoint ep) =>
        new(
            baseUrl: ep.BaseUrl,
            apiKeys: ep.ResolveApiKeys(),
            models: ep.ResolveModels(),
            maxRpmPerKey: ep.MaxRpmPerKey,
            utcNowProvider: _cloudUtcNow);

    public void UpdateEndpoint(LLMTrack track, LLMTrackEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (track == LLMTrack.LocalHighFreq)
        {
            _local = endpoint;
            Volatile.Write(ref _localSlotProbeState, 0);
            Volatile.Write(ref _localCacheHintsRejected, 0);
            Volatile.Write(ref _localPenaltyRejected, 0);
            Volatile.Write(ref _localStreamOptionsRejected, 0);
        }
        else
        {
            _cloud = endpoint;
            _cloudKeyRing = BuildCloudKeyRing(endpoint);
            _cloudThinkingParamRejectedModels.Clear();
            _cloudPenaltyRejectedModels.Clear();
            _cloudStreamOptionsRejectedModels.Clear();
        }
    }

    public sealed class SseUsageStats
    {
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }
        public int CachedTokens { get; set; }
    }

    private sealed record CloudSendOutcome(
        HttpResponseMessage? Response,
        string UsedModel,
        string SlotTransitionLabel,
        bool AnyTimeout,
        bool AnyNetworkError,
        int RetryCount = 0);

    /// <summary>
    /// 统一云端多 Key 轮询 + RPM 令牌桶 + 429/503/超时秒切重试 + 混合思考参数自适应降级 + 多模型热备发送器。
    /// 对外仅返回脱敏槽位号（Key#1→Key#2），绝不泄露任何 Key 字符。
    /// </summary>
    private async Task<CloudSendOutcome> SendCloudWithFailoverAsync(
        LLMTrackEndpoint ep,
        string url,
        HttpCompletionOption completionOption,
        Func<string, bool, string> buildPayloadJson,
        CancellationToken externalCt,
        string? preferredModelOverride = null)
    {
        var ring = _cloudKeyRing;
        if (!ring.HasAnyKey)
            return new CloudSendOutcome(null, ep.Model, string.Empty, false, false, 0);

        var triedSlots = new HashSet<int>();
        var triedLabels = new List<string>(4);
        int maxAttempts = Math.Clamp(ring.KeyCount + (ring.ModelCount > 1 ? 1 : 0), 1, 5);
        bool anyTimeout = false;
        bool anyNetworkError = false;
        string lastModel = !string.IsNullOrWhiteSpace(preferredModelOverride) ? preferredModelOverride.Trim() : ring.ActiveModel;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            var lease = ring.AcquireNextSlot(triedSlots, preferredModelOverride);
            if (lease == null)
            {
                // 若所有 Key 均已尝试但刚发生模型轮转，允许重置已尝试集合用新备选模型再探 1 次
                break;
            }

            triedSlots.Add(lease.SlotIndex);
            triedLabels.Add(lease.SlotLabel);
            lastModel = lease.Model;

            // 单 Key 令牌桶平滑等待（防止单 Key 撞爆 40 RPM；受外部取消令牌约束）
            if (lease.WaitBeforeSend > TimeSpan.Zero)
            {
                var cappedWait = lease.WaitBeforeSend > TimeSpan.FromSeconds(15)
                    ? TimeSpan.FromSeconds(15)
                    : lease.WaitBeforeSend;
                try
                {
                    await _delayAsync(cappedWait, externalCt);
                }
                catch (OperationCanceledException)
                {
                    return new CloudSendOutcome(null, lastModel, string.Join("→", triedLabels), false, false);
                }
            }

            bool sendThinkingFalse = CloudApiKeyRing.IsHybridThinkingModel(lease.Model)
                && !_cloudThinkingParamRejectedModels.ContainsKey(lease.Model);

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            attemptCts.CancelAfter(ep.Timeout);

            async Task<HttpResponseMessage> PostOnceAsync(bool includeThinkingFalse)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                if (!string.IsNullOrWhiteSpace(lease.SecretKey))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lease.SecretKey);
                req.Content = new StringContent(buildPayloadJson(lease.Model, includeThinkingFalse), Encoding.UTF8, "application/json");
                return await _http.SendAsync(req, completionOption, attemptCts.Token);
            }

            HttpResponseMessage? resp = null;
            try
            {
                resp = await PostOnceAsync(sendThinkingFalse);

                // 混合思考模型若不支持 chat_template_kwargs.enable_thinking，立即记忆并回退标准请求体
                if (sendThinkingFalse && ((int)resp.StatusCode is 400 or 422))
                {
                    _cloudThinkingParamRejectedModels.TryAdd(lease.Model, 1);
                    resp.Dispose();
                    resp = await PostOnceAsync(includeThinkingFalse: false);
                }

                if (resp.IsSuccessStatusCode)
                {
                    ring.ReportSuccess(lease.SlotIndex, triedLabels);
                    return new CloudSendOutcome(resp, lease.Model, string.Join("→", triedLabels), false, false, Math.Max(0, triedLabels.Count - 1));
                }

                var retryAfter = CloudApiKeyRing.ParseRetryAfter(resp.Headers, _cloudUtcNow());
                bool isFailoverCode = resp.StatusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.GatewayTimeout
                    or HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden
                    or HttpStatusCode.InternalServerError;

                if (isFailoverCode)
                {
                    ring.ReportFailure(lease.SlotIndex, resp.StatusCode, retryAfter, isTimeout: false, out bool rotated);
                    if (rotated) triedSlots.Clear(); // 切换到了热备模型，允许再用健康 Key 尝试一次新模型

                    // 若仍有重试机会且后续还有可用槽位，释放失败响应并立刻透明切换下一健康 Key/模型重试
                    if (attempt + 1 < maxAttempts)
                    {
                        resp.Dispose();
                        continue;
                    }
                }

                return new CloudSendOutcome(resp, lease.Model, string.Join("→", triedLabels), anyTimeout, anyNetworkError, Math.Max(0, triedLabels.Count - 1));
            }
            catch (OperationCanceledException) when (!externalCt.IsCancellationRequested)
            {
                resp?.Dispose();
                anyTimeout = true;
                ring.ReportFailure(lease.SlotIndex, statusCode: null, retryAfterHeader: null, isTimeout: true, out bool rotated);
                if (rotated) triedSlots.Clear();
                if (attempt + 1 < maxAttempts)
                    continue;
            }
            catch (HttpRequestException)
            {
                resp?.Dispose();
                anyNetworkError = true;
                ring.ReportFailure(lease.SlotIndex, HttpStatusCode.ServiceUnavailable, retryAfterHeader: null, isTimeout: false, out bool rotated);
                if (rotated) triedSlots.Clear();
                if (attempt + 1 < maxAttempts)
                    continue;
            }
        }

        return new CloudSendOutcome(null, lastModel, string.Join("→", triedLabels), anyTimeout, anyNetworkError, Math.Max(0, triedLabels.Count - 1));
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

        if (track == LLMTrack.CloudHighQuality && !_cloudKeyRing.HasAnyKey)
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

            string BuildPayloadJsonFor(string modelName, bool includeImage, bool includeThinkingFalse)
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
                        model = modelName,
                        temperature = 0.65,
                        max_tokens = 2048,
                        chat_template_kwargs = new { enable_thinking = false },
                        messages
                    }, CompactJsonOptions);
                }

                return JsonSerializer.Serialize(new
                {
                    model = modelName,
                    temperature = 0.65,
                    max_tokens = 1400,
                    chat_template_kwargs = includeThinkingFalse ? new { enable_thinking = false } : null,
                    response_format = new { type = "json_object" },
                    messages
                }, CompactJsonOptions);
            }

            HttpResponseMessage? activeResp = null;
            HttpResponseMessage? fallbackResp = null;
            string usedModelName = ep.Model;
            string slotLabel = string.Empty;

            if (track == LLMTrack.CloudHighQuality)
            {
                var outcome = await SendCloudWithFailoverAsync(
                    ep,
                    url,
                    HttpCompletionOption.ResponseContentRead,
                    (m, thinkOff) => BuildPayloadJsonFor(m, useVision, thinkOff),
                    externalCt);
                activeResp = outcome.Response;
                usedModelName = outcome.UsedModel;
                slotLabel = outcome.SlotTransitionLabel;
                if (activeResp == null)
                {
                    sw.Stop();
                    Volatile.Write(ref _lastLatencyMs, sw.Elapsed.TotalMilliseconds);
                    if (outcome.AnyTimeout)
                    {
                        Interlocked.Increment(ref _timedOutRequests);
                        Volatile.Write(ref _lastStatus, $"云端超时熔断[{slotLabel}]");
                    }
                    else
                    {
                        Interlocked.Increment(ref _failedRequests);
                        Volatile.Write(ref _lastStatus, $"云端不可达[{slotLabel}]");
                    }
                    return result;
                }
            }
            else
            {
                async Task<HttpResponseMessage> PostAsync(bool includeImage)
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, url);
                    if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                    req.Content = new StringContent(BuildPayloadJsonFor(ep.Model, includeImage, includeThinkingFalse: true), Encoding.UTF8, "application/json");
                    return await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
                }

                activeResp = await PostAsync(useVision);
            }

            // 若目标端点当前加载的是纯文本模型不支持 image_url (400/415/422)，自动无感降级纯文本重试！
            if (useVision && ((int)activeResp.StatusCode is 400 or 415 or 422))
            {
                useVision = false;
                if (track == LLMTrack.CloudHighQuality)
                {
                    activeResp.Dispose();
                    var retryOutcome = await SendCloudWithFailoverAsync(
                        ep,
                        url,
                        HttpCompletionOption.ResponseContentRead,
                        (m, thinkOff) => BuildPayloadJsonFor(m, includeImage: false, thinkOff),
                        externalCt);
                    fallbackResp = retryOutcome.Response;
                    activeResp = fallbackResp;
                    usedModelName = retryOutcome.UsedModel;
                    slotLabel = retryOutcome.SlotTransitionLabel;
                    if (activeResp == null)
                    {
                        Interlocked.Increment(ref _failedRequests);
                        Volatile.Write(ref _lastStatus, "云端降级纯文本失败");
                        return result;
                    }
                }
                else
                {
                    activeResp.Dispose();
                    var req = new HttpRequestMessage(HttpMethod.Post, url);
                    if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                    req.Content = new StringContent(BuildPayloadJsonFor(ep.Model, includeImage: false, includeThinkingFalse: true), Encoding.UTF8, "application/json");
                    fallbackResp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
                    activeResp = fallbackResp;
                }
            }

            try
            {
                if (!activeResp.IsSuccessStatusCode)
                {
                    Interlocked.Increment(ref _failedRequests);
                    string sTag = string.IsNullOrWhiteSpace(slotLabel) ? "" : $"[{slotLabel}]";
                    Volatile.Write(ref _lastStatus, $"HTTP {(int)activeResp.StatusCode}{sTag} 已降级");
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
                    string sTag = string.IsNullOrWhiteSpace(slotLabel) ? "" : $"[{slotLabel}]";
                    Volatile.Write(ref _lastStatus, $"{vTag}成功({usedModelName}){sTag} {sw.Elapsed.TotalMilliseconds:F0}ms");
                }
                else
                {
                    Interlocked.Increment(ref _failedRequests);
                    Volatile.Write(ref _lastStatus, "JSON 无有效决策(已降级)");
                }
            }
            finally
            {
                if (fallbackResp != null && !ReferenceEquals(fallbackResp, activeResp))
                    fallbackResp.Dispose();
                activeResp.Dispose();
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
        string? legacyActionHint = null,
        string? planStatus = null,
        string[]? pinnedFacts = null,
        Action<LlmCallTelemetry>? onCallTelemetry = null,
        object? secretAgenda = null,
        bool hasSabotageAlert = false,
        string? avoidRepeatHint = null,
        bool preferLightweightModel = false,
        object? torchLegacy = null,
        object? arcContext = null)
    {
        var ep = track == LLMTrack.LocalHighFreq ? _local : _cloud;
        if (string.IsNullOrWhiteSpace(ep.BaseUrl))
        {
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "未配置 BaseUrl");
            onCallTelemetry?.Invoke(new LlmCallTelemetry(npc.Id, npc.Name, 0, 0, 0, TimedOut: false, MalformedJson: false, Succeeded: false, IsMock: false));
            return null;
        }
        if (track == LLMTrack.CloudHighQuality && !_cloudKeyRing.HasAnyKey)
        {
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "云端未配置 API Key");
            onCallTelemetry?.Invoke(new LlmCallTelemetry(npc.Id, npc.Name, 0, 0, 0, TimedOut: false, MalformedJson: false, Succeeded: false, IsMock: false));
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
                foodStatus = npc.SuppliesDays >= 3.5f || (remainingCountdownHours > 0f && npc.SuppliesDays >= MathF.Max(2.5f, (remainingCountdownHours / 24.0f) * 2.0f))
                    ? $"已充足(远超当前{(remainingCountdownHours > 0f ? $"T-{remainingCountdownHours:F1}h" : "近期")}需求,勿再挤超市)"
                    : (npc.SuppliesDays < 1.0f ? "紧缺(急需补粮)" : null),
                hp = MathF.Round(npc.Health, 2),
                inShelterId = npc.ShelteredInId,
                myAfflictions = npc.HasAnyDistress ? npc.GetCompactDistressTag() : null,
                safe = npc.InSafeZone,
                action = npc.CurrentAction.ToString(),
                planStatus = string.IsNullOrWhiteSpace(planStatus) ? null : planStatus,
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

            bool foodAbundant = npc.SuppliesDays >= 3.5f
                || (remainingCountdownHours > 0f && npc.SuppliesDays >= MathF.Max(2.5f, (remainingCountdownHours / 24.0f) * 2.0f));
            var hintsSb = new StringBuilder(256);
            if (foodAbundant)
                hintsSb.Append($"【口粮已足】已带{npc.SuppliesDays:F1}天口粮(远超当前{(remainingCountdownHours > 0f ? $"剩余{remainingCountdownHours:F1}h" : "近期")}需求),别再去超市；分流:医院hospital重症疗伤,药店pharmacy领急救药,图书馆library查前代知识/线索,工坊workshop造装/修车,雷达哨radar_station测前兆;");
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
                    hintsSb.Append("团队协作提示:关键阶段须由正式KOL(率>=2追随者)带队统一完成，单人推进无效！请勿再填crisisAction碰壁，请立即通过社交交互发起倡议建派(becomeKol+doctrineName+manifesto)或推举/响应加入可靠领袖(endorseNpcId/followKolId)凝聚团队，同时可造工具(craftTool)或建掩体;");
                }
                else if (pauseAttempts || (hasBottleneck && !isSpecialist && !hasTool))
                {
                    if (isSpecialist && !hasTool)
                        hintsSb.Append("专业分工提示:当前危机阶段急需对症实体工具/专业实操，请先用craftTool研制对症检测/阻断工具、或与同伴协作并推举KOL统筹社区(becomeKol/endorseNpcId)，具备装备与同伴配合后立即推进;");
                    else
                        hintsSb.Append(foodAbundant
                            ? "社会分工提示:当前危机阶段正等待专业能力者备齐实体装备或达标KOL带队协作，请勿单人盲目碰壁！请把精力放在同等重要的协作与生存事务：推举或加入KOL凝聚团队(becomeKol/endorseNpcId/followKolId)、找专业同伴@互通线索、勘查停机坪/北山或修建郊区地堡;"
                            : "社会分工提示:当前危机阶段正等待专业能力者备齐实体装备或达标KOL带队协作，请勿单人盲目碰壁！请把精力放在同等重要的协作与生存事务：推举或加入KOL凝聚团队(becomeKol/endorseNpcId/followKolId)、找专业同伴@互通线索、囤粮自保或修建郊区地堡;");
                }
                else if (ShouldReceiveCrisisActionHint(
                    npc,
                    isSpecialist,
                    remainingCountdownHours,
                    hasFormalKol: activeKolIntel != null && activeKolIntel.Count > 0,
                    solvedStepsCount: ParseSolvedStepsFromBoard(crisisBoard)))
                {
                    hintsSb.Append($"你具高利他/专业对口/阵营责任或手持{npc.KnownClues.Count}条线索；若决定动手推进当前公开线索焦点，请将具体实操写入crisisAction:{{approach:\"<=36字实操\",partnerNpcId:同伴id}}(勿只写在speech嘴上)，仍可自由选择自保;");
                }
                else
                {
                    hintsSb.Append(foodAbundant
                        ? "灾前态度完全随你性格：可以观望吐槽、怀疑谣言、去资料馆/广场排查、修地堡探路或找人拌嘴，不必强求合作，也别再去超市囤粮;"
                        : "灾前态度完全随你性格：可以观望吐槽、怀疑谣言、先囤粮修地堡或找人拌嘴，不必强求合作;");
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
            if (hasSabotageAlert)
                hintsSb.Append("【暗流警报】城内出现疑似人为破坏或异常破绽，若目击可疑行径/口误，可填accuseNpcId+accuseReason公开质询(KOL2票+同伴1票满3票公决驱逐);");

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
                        bool readyToBoard = ehObj.GetType().GetProperty("readyToBoard")?.GetValue(ehObj) is true;
                        bool inspected = ehObj.GetType().GetProperty("inspected")?.GetValue(ehObj) is true;
                        string fuelStr = ehObj.GetType().GetProperty("fuel")?.GetValue(ehObj)?.ToString() ?? "35%";
                        string? dutyNote = ehObj.GetType().GetProperty("dutyNote")?.GetValue(ehObj)?.ToString();

                        if (!string.IsNullOrWhiteSpace(dutyNote))
                            hintsSb.Append($"【职责提醒】{dutyNote}；");

                        if (!npc.IsBoardedEvacAircraft)
                        {
                            if (!readyToBoard)
                            {
                                hintsSb.Append($"【停机坪开放·抢修抢座】城郊停机坪(helipad)仅有8座直升机，油仅{fuelStr}{(inspected ? "" : "且待检")}，须先用储油泵加满油(不扣口粮)并检毕后才能登机；去留由你自决(赴helipad或留城破局/修地堡)；");
                            }
                            else
                            {
                                hintsSb.Append("【停机坪开放·抢座】城郊停机坪(helipad)直升机已油满检毕！仅8座先到先得，去留由你自决(赴helipad或留城破局/修地堡)；");
                            }
                        }
                    }
                }
            }

            string voiceStyle = BuildNpcVoiceStyle(npc);
            string? avoidRepeat = BuildAvoidRepeatHint(npc, avoidRepeatHint);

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
                pinnedFacts = pinnedFacts != null && pinnedFacts.Length > 0 ? pinnedFacts : null,
                crisisBoard,
                spatial = spatialContext,
                activeKols = activeKolIntel != null && activeKolIntel.Count > 0 ? activeKolIntel : null,
                leaderCandidates = leaderCandidates != null && leaderCandidates.Count > 0 ? leaderCandidates : null,
                recentEvents = recentEvents != null && recentEvents.Count > 0 ? recentEvents : null,
                recentChats = recentChats != null && recentChats.Count > 0 ? recentChats : null,
                voiceStyle,
                avoidRepeat,
                me = npcPayload,
                torchLegacy,
                arcContext,
                secretAgenda,
                activeHints = hintsSb.ToString()
            }, CompactJsonOptions);

            string singleSysPrompt = StaticSingleStreamingSystemPrompt;
            Volatile.Write(ref _lastPromptChars, singleSysPrompt.Length + userTextJson.Length);

            bool useVision = !string.IsNullOrWhiteSpace(sceneImageBase64);
            string url = $"{ep.BaseUrl.TrimEnd('/')}/chat/completions";

            string BuildStreamPayloadFor(string modelName, bool includeImage, bool includeLocalCacheHints, bool includeThinkingFalse, bool includePenalties, bool includeStreamOptions)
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
                    bool useSlot0 = includeLocalCacheHints && Volatile.Read(ref _localSlotProbeState) == 2;
                    return JsonSerializer.Serialize(new
                    {
                        model = modelName,
                        stream = true,
                        stream_options = includeStreamOptions ? new { include_usage = true } : null,
                        temperature = MainThoughtTemperature,
                        presence_penalty = includePenalties ? (double?)MainThoughtPresencePenalty : null,
                        frequency_penalty = includePenalties ? (double?)MainThoughtFrequencyPenalty : null,
                        max_tokens = 1024,
                        cache_prompt = includeLocalCacheHints ? (bool?)true : null,
                        id_slot = useSlot0 ? (int?)0 : null,
                        chat_template_kwargs = new { enable_thinking = false },
                        messages
                    }, CompactJsonOptions);
                }

                return JsonSerializer.Serialize(new
                {
                    model = modelName,
                    stream = true,
                    stream_options = includeStreamOptions ? new { include_usage = true } : null,
                    temperature = MainThoughtTemperature,
                    presence_penalty = includePenalties ? (double?)MainThoughtPresencePenalty : null,
                    frequency_penalty = includePenalties ? (double?)MainThoughtFrequencyPenalty : null,
                    max_tokens = 1200,
                    chat_template_kwargs = includeThinkingFalse ? new { enable_thinking = false } : null,
                    messages
                }, CompactJsonOptions);
            }

            if (track == LLMTrack.LocalHighFreq)
                TriggerLocalSlotProbeIfNeeded(ep);

            bool useLocalCacheHints = track == LLMTrack.LocalHighFreq && Volatile.Read(ref _localCacheHintsRejected) == 0;
            bool useLocalPenalties = track == LLMTrack.LocalHighFreq && Volatile.Read(ref _localPenaltyRejected) == 0;
            bool useLocalStreamOptions = track == LLMTrack.LocalHighFreq && Volatile.Read(ref _localStreamOptionsRejected) == 0;
            string? cloudModelOverride = (track == LLMTrack.CloudHighQuality && preferLightweightModel && _cloudKeyRing.ModelCount > 1)
                ? _cloudKeyRing.LightweightModel
                : null;
            string targetCloudModelForFlags = cloudModelOverride ?? _cloudKeyRing.ActiveModel;
            bool useCloudPenalties = track == LLMTrack.CloudHighQuality && !_cloudPenaltyRejectedModels.ContainsKey(targetCloudModelForFlags);
            bool useCloudStreamOptions = track == LLMTrack.CloudHighQuality && !_cloudStreamOptionsRejectedModels.ContainsKey(targetCloudModelForFlags);
            HttpResponseMessage? activeResp = null;
            HttpResponseMessage? fallbackResp = null;
            string usedModelName = ep.Model;
            string slotLabel = string.Empty;
            int totalRetryCount = 0;

            if (track == LLMTrack.CloudHighQuality)
            {
                var outcome = await SendCloudWithFailoverAsync(
                    ep,
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    (m, thinkOff) => BuildStreamPayloadFor(
                        m,
                        useVision,
                        includeLocalCacheHints: false,
                        thinkOff,
                        useCloudPenalties && !_cloudPenaltyRejectedModels.ContainsKey(m),
                        useCloudStreamOptions && !_cloudStreamOptionsRejectedModels.ContainsKey(m)),
                    externalCt,
                    cloudModelOverride);
                activeResp = outcome.Response;
                usedModelName = outcome.UsedModel;
                slotLabel = outcome.SlotTransitionLabel;
                totalRetryCount += outcome.RetryCount;

                // 遇后端不支持 stream_options 或 presence_penalty/frequency_penalty 返回 400/422 时，自动记住并降级去掉对应扩展参数重试
                if (activeResp != null && useCloudStreamOptions && ((int)activeResp.StatusCode is 400 or 422))
                {
                    _cloudStreamOptionsRejectedModels.TryAdd(usedModelName, 1);
                    useCloudStreamOptions = false;
                    totalRetryCount++;
                    activeResp.Dispose();
                    var noStreamOptOutcome = await SendCloudWithFailoverAsync(
                        ep,
                        url,
                        HttpCompletionOption.ResponseHeadersRead,
                        (m, thinkOff) => BuildStreamPayloadFor(m, useVision, includeLocalCacheHints: false, thinkOff, useCloudPenalties && !_cloudPenaltyRejectedModels.ContainsKey(m), includeStreamOptions: false),
                        externalCt,
                        cloudModelOverride);
                    activeResp = noStreamOptOutcome.Response;
                    usedModelName = noStreamOptOutcome.UsedModel;
                    slotLabel = noStreamOptOutcome.SlotTransitionLabel;
                    totalRetryCount += noStreamOptOutcome.RetryCount;
                }

                if (activeResp != null && useCloudPenalties && ((int)activeResp.StatusCode is 400 or 422))
                {
                    _cloudPenaltyRejectedModels.TryAdd(usedModelName, 1);
                    useCloudPenalties = false;
                    totalRetryCount++;
                    activeResp.Dispose();
                    var noPenaltyOutcome = await SendCloudWithFailoverAsync(
                        ep,
                        url,
                        HttpCompletionOption.ResponseHeadersRead,
                        (m, thinkOff) => BuildStreamPayloadFor(m, useVision, includeLocalCacheHints: false, thinkOff, includePenalties: false, includeStreamOptions: useCloudStreamOptions && !_cloudStreamOptionsRejectedModels.ContainsKey(m)),
                        externalCt,
                        cloudModelOverride);
                    activeResp = noPenaltyOutcome.Response;
                    usedModelName = noPenaltyOutcome.UsedModel;
                    slotLabel = noPenaltyOutcome.SlotTransitionLabel;
                    totalRetryCount += noPenaltyOutcome.RetryCount;
                }

                if (activeResp == null)
                {
                    sw.Stop();
                    double failMs = sw.Elapsed.TotalMilliseconds;
                    Volatile.Write(ref _lastLatencyMs, failMs);
                    if (!externalCt.IsCancellationRequested)
                    {
                        if (outcome.AnyTimeout)
                        {
                            Interlocked.Increment(ref _timedOutRequests);
                            Volatile.Write(ref _lastStatus, $"流式超时[{slotLabel}]");
                        }
                        else
                        {
                            Interlocked.Increment(ref _failedRequests);
                            Volatile.Write(ref _lastStatus, $"云端不可达[{slotLabel}]");
                        }
                        onCallTelemetry?.Invoke(new LlmCallTelemetry(npc.Id, npc.Name, outcome.AnyTimeout ? failMs / 1000.0 : 0.0, 0.0, failMs / 1000.0, TimedOut: outcome.AnyTimeout, MalformedJson: false, Succeeded: false, IsMock: false, RetryCount: totalRetryCount));
                    }
                    else
                    {
                        Volatile.Write(ref _lastStatus, "流式已取消");
                    }
                    return null;
                }
            }
            else
            {
                async Task<HttpResponseMessage> SendStreamAsync(bool includeImage, bool includeHints, bool includePenalties, bool includeStreamOptions)
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, url);
                    if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                    req.Content = new StringContent(BuildStreamPayloadFor(ep.Model, includeImage, includeHints, includeThinkingFalse: true, includePenalties, includeStreamOptions), Encoding.UTF8, "application/json");
                    return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                }

                activeResp = await SendStreamAsync(useVision, useLocalCacheHints, useLocalPenalties, useLocalStreamOptions);
                if (useLocalStreamOptions && ((int)activeResp.StatusCode is 400 or 422))
                {
                    Volatile.Write(ref _localStreamOptionsRejected, 1);
                    useLocalStreamOptions = false;
                    totalRetryCount++;
                    activeResp.Dispose();
                    fallbackResp = await SendStreamAsync(useVision, useLocalCacheHints, useLocalPenalties, includeStreamOptions: false);
                    activeResp = fallbackResp;
                }
                if (useLocalCacheHints && ((int)activeResp.StatusCode is 400 or 422))
                {
                    Volatile.Write(ref _localCacheHintsRejected, 1);
                    useLocalCacheHints = false;
                    totalRetryCount++;
                    activeResp.Dispose();
                    fallbackResp = await SendStreamAsync(useVision, includeHints: false, useLocalPenalties, useLocalStreamOptions);
                    activeResp = fallbackResp;
                }
                if (useLocalPenalties && ((int)activeResp.StatusCode is 400 or 422))
                {
                    Volatile.Write(ref _localPenaltyRejected, 1);
                    useLocalPenalties = false;
                    totalRetryCount++;
                    activeResp.Dispose();
                    fallbackResp = await SendStreamAsync(useVision, useLocalCacheHints, includePenalties: false, useLocalStreamOptions);
                    activeResp = fallbackResp;
                }
            }

            if (useVision && ((int)activeResp.StatusCode is 400 or 415 or 422))
            {
                useVision = false;
                if (track == LLMTrack.CloudHighQuality)
                {
                    totalRetryCount++;
                    activeResp.Dispose();
                    var retryOutcome = await SendCloudWithFailoverAsync(
                        ep,
                        url,
                        HttpCompletionOption.ResponseHeadersRead,
                        (m, thinkOff) => BuildStreamPayloadFor(m, includeImage: false, includeLocalCacheHints: false, thinkOff, useCloudPenalties && !_cloudPenaltyRejectedModels.ContainsKey(m), useCloudStreamOptions && !_cloudStreamOptionsRejectedModels.ContainsKey(m)),
                        externalCt,
                        cloudModelOverride);
                    fallbackResp = retryOutcome.Response;
                    activeResp = fallbackResp;
                    usedModelName = retryOutcome.UsedModel;
                    slotLabel = retryOutcome.SlotTransitionLabel;
                    totalRetryCount += retryOutcome.RetryCount;
                    if (activeResp == null)
                    {
                        Interlocked.Increment(ref _failedRequests);
                        Volatile.Write(ref _lastStatus, "云端降级纯文本流失败");
                        return null;
                    }
                }
                else
                {
                    totalRetryCount++;
                    activeResp.Dispose();
                    var req = new HttpRequestMessage(HttpMethod.Post, url);
                    if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                    req.Content = new StringContent(BuildStreamPayloadFor(ep.Model, includeImage: false, useLocalCacheHints, includeThinkingFalse: true, useLocalPenalties, useLocalStreamOptions), Encoding.UTF8, "application/json");
                    fallbackResp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    activeResp = fallbackResp;
                }
            }

            try
            {
                if (!activeResp.IsSuccessStatusCode)
                {
                    Interlocked.Increment(ref _failedRequests);
                    string sTag = string.IsNullOrWhiteSpace(slotLabel) ? "" : $"[{slotLabel}]";
                    Volatile.Write(ref _lastStatus, $"HTTP {(int)activeResp.StatusCode}{sTag} 流式降级");
                    return null;
                }

                string contentType = activeResp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                string accumulatedContent;
                double ttftMs = -1;
                var usageStats = new SseUsageStats();

                if (contentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase)
                    || contentType.Contains("text/plain", StringComparison.OrdinalIgnoreCase))
                {
                    accumulatedContent = await ReadSseContentAsync(
                        activeResp,
                        npc.Id,
                        onStreamPartial,
                        onFirstToken: () => { if (ttftMs < 0) ttftMs = sw.Elapsed.TotalMilliseconds; },
                        cts.Token,
                        usageStats);
                }
                else
                {
                    // 自动兼容部分返回非 SSE 或未标 event-stream 头但正文仍是 data: 的本地网关
                    string rawText = await activeResp.Content.ReadAsStringAsync(cts.Token);
                    ttftMs = sw.Elapsed.TotalMilliseconds;
                    if (rawText.TrimStart().StartsWith("data:", StringComparison.Ordinal))
                    {
                        accumulatedContent = ParseSseRawText(rawText, npc.Id, onStreamPartial, usageStats);
                    }
                    else
                    {
                        TryExtractUsageFromJson(rawText, usageStats);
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
                    string sTag = string.IsNullOrWhiteSpace(slotLabel) ? "" : $"[{slotLabel}]";
                    Volatile.Write(ref _lastStatus, $"⚡流式{vTag}({usedModelName}){sTag} {totalMs / 1000.0:F1}s (首字{ttftMs / 1000.0:F1}s+生{genMs / 1000.0:F1}s)");
                    onCallTelemetry?.Invoke(new LlmCallTelemetry(
                        npc.Id, npc.Name, ttftMs / 1000.0, genMs / 1000.0, totalMs / 1000.0,
                        TimedOut: false, MalformedJson: false, Succeeded: true, IsMock: false,
                        InputTokens: usageStats.InputTokens,
                        OutputTokens: usageStats.OutputTokens,
                        CachedTokens: usageStats.CachedTokens,
                        RetryCount: totalRetryCount));
                    return parsed;
                }

                Interlocked.Increment(ref _failedRequests);
                Interlocked.Increment(ref _malformedJsonRequests);
                Volatile.Write(ref _lastStatus, "流式JSON解析为空");
                onCallTelemetry?.Invoke(new LlmCallTelemetry(
                    npc.Id, npc.Name, ttftMs / 1000.0, genMs / 1000.0, totalMs / 1000.0,
                    TimedOut: false, MalformedJson: true, Succeeded: false, IsMock: false,
                    InputTokens: usageStats.InputTokens,
                    OutputTokens: usageStats.OutputTokens,
                    CachedTokens: usageStats.CachedTokens,
                    RetryCount: totalRetryCount));
                return null;
            }
            finally
            {
                if (fallbackResp != null && !ReferenceEquals(fallbackResp, activeResp))
                    fallbackResp.Dispose();
                activeResp.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            double totalMs = sw.Elapsed.TotalMilliseconds;
            Volatile.Write(ref _lastLatencyMs, totalMs);
            bool isCallerAbort = externalCt.IsCancellationRequested;
            if (!isCallerAbort)
                Interlocked.Increment(ref _timedOutRequests);
            Volatile.Write(ref _lastStatus, isCallerAbort ? "流式已取消" : $"流式超时({ep.Timeout.TotalMilliseconds:F0}ms)");
            if (!isCallerAbort)
                onCallTelemetry?.Invoke(new LlmCallTelemetry(npc.Id, npc.Name, totalMs / 1000.0, 0.0, totalMs / 1000.0, TimedOut: true, MalformedJson: false, Succeeded: false, IsMock: false));
            return null;
        }
        catch (HttpRequestException)
        {
            sw.Stop();
            double totalMs = sw.Elapsed.TotalMilliseconds;
            Volatile.Write(ref _lastLatencyMs, totalMs);
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, track == LLMTrack.LocalHighFreq ? "本地LLM未连接" : "云端不可达");
            onCallTelemetry?.Invoke(new LlmCallTelemetry(npc.Id, npc.Name, 0.0, 0.0, totalMs / 1000.0, TimedOut: false, MalformedJson: false, Succeeded: false, IsMock: false));
            return null;
        }
        catch (JsonException)
        {
            sw.Stop();
            double totalMs = sw.Elapsed.TotalMilliseconds;
            Volatile.Write(ref _lastLatencyMs, totalMs);
            Interlocked.Increment(ref _failedRequests);
            Interlocked.Increment(ref _malformedJsonRequests);
            Volatile.Write(ref _lastStatus, "流式JSON畸形");
            onCallTelemetry?.Invoke(new LlmCallTelemetry(npc.Id, npc.Name, 0.0, 0.0, totalMs / 1000.0, TimedOut: false, MalformedJson: true, Succeeded: false, IsMock: false));
            return null;
        }
        catch (InvalidOperationException)
        {
            sw.Stop();
            double totalMs = sw.Elapsed.TotalMilliseconds;
            Volatile.Write(ref _lastLatencyMs, totalMs);
            Interlocked.Increment(ref _failedRequests);
            Volatile.Write(ref _lastStatus, "端点无效");
            onCallTelemetry?.Invoke(new LlmCallTelemetry(npc.Id, npc.Name, 0.0, 0.0, totalMs / 1000.0, TimedOut: false, MalformedJson: false, Succeeded: false, IsMock: false));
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
        CancellationToken externalCt = default,
        DisasterIntensityPreset intensityPreset = DisasterIntensityPreset.HighRiskApocalypse)
    {
        var ep = track == LLMTrack.LocalHighFreq ? _local : _cloud;
        if (string.IsNullOrWhiteSpace(ep.BaseUrl)) return null;
        if (track == LLMTrack.CloudHighQuality && !_cloudKeyRing.HasAnyKey) return null;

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

            string intensityGoal = intensityPreset switch
            {
                DisasterIntensityPreset.AbyssTier4 => wantCompound
                    ? "灭世深渊(固定Ⅳ级双灾)：主灾coverage需0.87~0.96且伴随高强度多维次生破坏"
                    : "灭世深渊(固定Ⅳ级超级单灾)：严禁拼盘，保持单一主题纯净，但coverage需0.87~0.96且爆发多重强次生灾害(如热浪+野火+断电+饥荒)",
                DisasterIntensityPreset.HighRiskApocalypse => wantCompound
                    ? "高危末日(Ⅲ~Ⅳ级双灾)：主灾coverage需0.72~0.94并具备明显跨维度联动伤害"
                    : "高危末日(Ⅲ~Ⅳ级超级单灾)：严禁拼盘，保持单一主题纯净，coverage需0.78~0.95且附带强次生灾害",
                DisasterIntensityPreset.StandardEvolution => "标准演化(Ⅱ~Ⅳ级，无Ⅰ级)：主灾coverage至少0.56以上",
                _ => "全谱随机(Ⅰ~Ⅳ级)：coverage在0.32~0.98间自由发挥"
            };

            string userJson = JsonSerializer.Serialize(new
            {
                seed,
                disasterCount = count,
                intensityGoal,
                creativeDirections = wantCompound ? new[] { angle1, angle2 } : new[] { angle1 }
            }, CompactJsonOptions);

            const string sysPrompt =
                "你是3D城市灾难演化沙盒的灾害创意导演。请严格围绕给定的随机灵感方向（全面覆盖火山、地震、海啸、洪水、大雪极寒、极热干旱、缺粮饥荒、瘟疫病毒、丧尸围城、外星入侵、国家战争、核弹袭击、龙卷风、EMP、陨石等全谱系灾种，不设固定剧情，绝不千篇一律！），自由原创本局独特的城市灾难，并为其设计真实物理参数与空间覆盖范围！\n" +
                "请务必遵守user中的intensityGoal与disasterCount（单灾时保持主题纯净但可通过高覆幅与强次生多维伤害体现灭城/灭世压迫感）。\n" +
                "coveragePattern必须从以下7种中自由挑选:localized(多核局部),sweeping(单向推进锋面),moving_eye(游走风暴眼),encircle(四面缩圈合围),strikes(随机天降打击),blanket(全城波峰笼罩),safe_ambush(高地逆向异变)。coverage为0.32~1.00。\n" +
                "7维物理权重[0.0~1.0]:fire(烈焰高温/核爆/火山),toxic(毒雾/酸雨/核辐射/病毒污染),kinetic(地震/海啸/洪水/轰炸/陨石冲击),thermal(极寒暴雪/酷热干旱失温),emp(电磁瘫痪/水淹断电/毁路),spoil(粮食腐败/大旱缺粮加速消耗),mutate(瘟疫/病毒/丧尸/孢子感染异变)，至少突出2~3项贴合该灾种物理本质的核心特征(0.6~0.98)。rgb为3D雾效颜色[0..1,0..1,0..1]，vfx选explosion/meteor/lightning/beam/shock/plume。\n" +
                "严格输出纯JSON:{\"disasters\":[{\"name\":\"<=12字灾变名\",\"desc\":\"<=34字机制与危害\",\"deathCause\":\"<=10字死因\",\"precursor\":\"<=26字灾前异象\",\"pattern\":\"moving_eye\",\"coverage\":0.82,\"fire\":0.1,\"toxic\":0.85,\"kinetic\":0.3,\"thermal\":0.2,\"emp\":0.1,\"spoil\":0.6,\"mutate\":0.4,\"rgb\":[0.8,0.9,0.2],\"vfx\":\"plume\"}]}";

            string BuildDisasterPayload(string modelName, bool includeThinkingFalse) => JsonSerializer.Serialize(new
            {
                model = modelName,
                temperature = 0.92,
                max_tokens = 900,
                chat_template_kwargs = includeThinkingFalse ? new { enable_thinking = false } : null,
                messages = new object[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userJson }
                }
            }, CompactJsonOptions);

            string url = $"{ep.BaseUrl.TrimEnd('/')}/chat/completions";
            HttpResponseMessage? resp = null;
            try
            {
                if (track == LLMTrack.CloudHighQuality)
                {
                    var cloudEp = new LLMTrackEndpoint
                    {
                        BaseUrl = ep.BaseUrl,
                        ApiKey = ep.ApiKey,
                        ApiKeys = ep.ApiKeys,
                        Model = ep.Model,
                        FallbackModels = ep.FallbackModels,
                        MaxRpmPerKey = ep.MaxRpmPerKey,
                        Timeout = TimeSpan.FromMilliseconds(Math.Min(ep.Timeout.TotalMilliseconds, 40000))
                    };
                    var outcome = await SendCloudWithFailoverAsync(cloudEp, url, HttpCompletionOption.ResponseContentRead, BuildDisasterPayload, externalCt);
                    resp = outcome.Response;
                }
                else
                {
                    using var localCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                    localCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(ep.Timeout.TotalMilliseconds, 40000)));
                    var req = new HttpRequestMessage(HttpMethod.Post, url);
                    if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                    req.Content = new StringContent(BuildDisasterPayload(ep.Model, includeThinkingFalse: true), Encoding.UTF8, "application/json");
                    resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, localCts.Token);
                }

                if (resp == null || !resp.IsSuccessStatusCode) return null;
                string raw = await resp.Content.ReadAsStringAsync(externalCt);
                string content = ExtractJsonObject(ExtractMessageContentFromNonStream(raw));
                if (string.IsNullOrWhiteSpace(content)) return null;

                var parsed = ParseDynamicDisastersJson(content);
                if (parsed == null || parsed.Count == 0) return parsed;
                return RandomDisasterFactory.CalibrateProfilesForPreset(parsed, intensityPreset, seed, treatAsCompoundOverride: parsed.Count >= 2);
            }
            finally
            {
                resp?.Dispose();
            }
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
        string? residentProfileSummary = null,
        Action<int>? onStreamCharProgress = null)
    {
        var ep = track == LLMTrack.LocalHighFreq ? _local : _cloud;
        if (string.IsNullOrWhiteSpace(ep.BaseUrl)) return null;
        if (track == LLMTrack.CloudHighQuality && !_cloudKeyRing.HasAnyKey) return null;

        var spec = difficultySpec ?? CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier1_LocalAnomaly);
        // 流式接收下将单次超时收紧至 25s，避免节点排队时用户长时间干等（超时后自动无感切至按灾种隔离的本地兜底蓝图）
        var planTimeout = TimeSpan.FromMilliseconds(Math.Min(ep.Timeout.TotalMilliseconds, 25000));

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
                $"1) 深度绑定当前居民特性：每个步骤的 suggestedJobs 必须 100% 选用 availableJobsInCity 中真实存在的市民职业（严禁编造城里没有的岗位如外交部长/航天专家）；同时考虑 residentDemographicsAndTraits 中的老兵经验、青壮体力、长者社区威望与专长配合，使全部 {spec.StepCount} 步流程正好需要本城居民互补协作！\n" +
                $"2) 生成 {spec.InitialClueCount} 条初始碎片线索(initialClues)，每条线索的 jobKeyword 必须能精准匹配 availableJobsInCity 中的真实职业，且线索视角必须贴合该职业的日常观察（例如骑手/司机发现路网或郊外异常、医生/药剂师发现病患或试剂异常、工程师/电工发现仪表管网异常、社区书记/长者听到邻里传闻）；其中 {spec.InitialClueCount - spec.NoiseClueCount} 条为真实碎片，必须 100% 投放核心地标/物理特征/材料，但【严禁直接剧透完整解法或写“已成功阻断”】；另含 {spec.NoiseClueCount} 条缺乏交叉印证的局部误判噪点(isNoise=true)。\n" +
                $"3) 共 {spec.StepCount} 步循序递进结构：第 1 ~ {spec.StepCount - 1} 步依次为「异常溯源 → 机理/次生源头核验 → 对症耗材/装备研制 → 协同布防准备」，最后第 {spec.StepCount} 步为须由 KOL 统一凝聚队伍并经真实物理部署完工的「全城协同阻断/应对执行」。\n" +
                "严格输出纯JSON:{\"title\":\"<=16字危机根源名\",\"secretRootCause\":\"<=45字隐藏真相\",\"steps\":[{\"stepIndex\":1,\"goalTitle\":\"<=14字\",\"secretMethod\":\"<=38字如何解决\",\"suggestedJobs\":\"仅填本城真实职业\",\"venue\":\"hospital/library/supermarket/center/any\",\"needCollab\":false,\"needTool\":false,\"needDiplomacy\":false,\"unlockClue\":\"<=34字攻克后解锁的新线索\"}],\"initialClues\":[{\"jobKeyword\":\"命中本城真实职业的2字关键词\",\"clue\":\"<=38字符合该职业日常视角的零散异常线索(禁剧透解法)\",\"isNoise\":false}]}";

            string BuildPlanPayload(string modelName, bool includeThinkingFalse) => JsonSerializer.Serialize(new
            {
                model = modelName,
                temperature = 0.85,
                max_tokens = 1800,
                stream = true,
                chat_template_kwargs = includeThinkingFalse ? new { enable_thinking = false } : null,
                messages = new object[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userJson }
                }
            }, CompactJsonOptions);

            string url = $"{ep.BaseUrl.TrimEnd('/')}/chat/completions";
            using var planCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            planCts.CancelAfter(planTimeout);
            HttpResponseMessage? resp = null;
            try
            {
                if (track == LLMTrack.CloudHighQuality)
                {
                    var cloudEp = new LLMTrackEndpoint
                    {
                        BaseUrl = ep.BaseUrl,
                        ApiKey = ep.ApiKey,
                        ApiKeys = ep.ApiKeys,
                        Model = ep.Model,
                        FallbackModels = ep.FallbackModels,
                        MaxRpmPerKey = ep.MaxRpmPerKey,
                        Timeout = planTimeout
                    };
                    var outcome = await SendCloudWithFailoverAsync(cloudEp, url, HttpCompletionOption.ResponseHeadersRead, BuildPlanPayload, planCts.Token);
                    resp = outcome.Response;
                }
                else
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, url);
                    if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                    req.Content = new StringContent(BuildPlanPayload(ep.Model, includeThinkingFalse: true), Encoding.UTF8, "application/json");
                    resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, planCts.Token);
                }

                if (resp == null || !resp.IsSuccessStatusCode) return null;

                string mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                string extractedText;
                if (mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    extractedText = await ReadPlainSseTextAsync(resp, onStreamCharProgress, planCts.Token);
                }
                else
                {
                    string raw = await resp.Content.ReadAsStringAsync(planCts.Token);
                    if (raw.TrimStart().StartsWith("data:", StringComparison.Ordinal))
                    {
                        extractedText = ParseSseRawText(raw, -1, null);
                        onStreamCharProgress?.Invoke(extractedText.Length);
                    }
                    else
                    {
                        extractedText = ExtractMessageContentFromNonStream(raw);
                        onStreamCharProgress?.Invoke(extractedText.Length);
                    }
                }

                string content = ExtractJsonObject(extractedText);
                if (string.IsNullOrWhiteSpace(content)) return null;

                return ParseCrisisPlanJson(content, disasterName);
            }
            finally
            {
                resp?.Dispose();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<string> ReadPlainSseTextAsync(
        HttpResponseMessage resp,
        Action<int>? onStreamCharProgress,
        CancellationToken ct)
    {
        var fullContent = new StringBuilder(1536);
        var thinkFilter = new CloudApiKeyRing.StreamThinkingFilter();
        int lastReportedLen = 0;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            string data = line.Length > 5 ? line[5..].Trim() : string.Empty;
            if (string.IsNullOrEmpty(data) || data == "[DONE]") break;

            if (TryExtractSseDeltaContent(data, out string rawDelta) && !string.IsNullOrEmpty(rawDelta))
            {
                string delta = thinkFilter.Push(rawDelta);
                if (string.IsNullOrEmpty(delta)) continue;
                fullContent.Append(delta);
                if (onStreamCharProgress != null && fullContent.Length - lastReportedLen >= 16)
                {
                    lastReportedLen = fullContent.Length;
                    onStreamCharProgress(lastReportedLen);
                }
            }
        }

        string tail = thinkFilter.FlushRemaining();
        if (!string.IsNullOrEmpty(tail))
            fullContent.Append(tail);

        string finalClean = CloudApiKeyRing.StripThinkingBlocks(fullContent.ToString());
        onStreamCharProgress?.Invoke(finalClean.Length);
        return finalClean;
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
        if (track == LLMTrack.CloudHighQuality && !_cloudKeyRing.HasAnyKey) return null;

        try
        {
            var completedStepsSummary = plan.Steps
                .Where(s => s.IsSolved)
                .Select(s => new
                {
                    stepIndex = s.StepIndex,
                    goal = s.GoalTitle,
                    acceptedSamples = plan.AcceptedApproachesByStep.TryGetValue(s.StepIndex, out var list)
                        ? list.Take(2).ToArray()
                        : Array.Empty<string>()
                })
                .ToArray();

            string userJson = JsonSerializer.Serialize(new
            {
                disaster = plan.DisasterType,
                hiddenRootCause = plan.SecretRootCause,
                completedStepsSummary = completedStepsSummary.Length > 0 ? completedStepsSummary : null,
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

            // 精简裁判系统提示词：明确禁止跨步复读前序已完成步骤话术，严禁串台放水
            const string sysPrompt =
                "你是灾难沙盒物理逻辑裁判，严格把关但不拖延收口。评估attemptApproach对evaluableSteps任一维度的推进：\n" +
                "1)并行匹配：在matchedStepIndex填最契合的stepIndex。\n" +
                "2)严格把关：纯复述现象/空喊口号/单人空想→advanced=false,progressDelta=0；若仅重复completedStepsSummary中已完成前序步骤的动作（如步4~6仍在复读步1排查图纸/锁阀），必须判advanced=false,progressDelta=0！existingProgress>=50且无装备无同伴协同→判0；有效新维度给15~25，有装备+现场28m协同落地给25~35（切勿要求本城不存在的职业）。\n" +
                "3)收口原则：当existingProgress>=90且方案紧扣当前目标有具体新实操/验证/复核动作（非复读前步、非空喊）→直接判advanced=true,stepCompleted=true,progressDelta=10完成收口，严禁以“进度已近完成/无新维度”拒签拖延！\n" +
                "4)严禁自相矛盾：feedback含“尚未/未能/缺乏/空喊/无法推进”时必须stepCompleted=false（空喊/无法推进则progressDelta=0）；unlockedClue仅在真突破且为客观物理新发现时填<=28字，否则null。\n" +
                "仅输出JSON:{\"matchedStepIndex\":1,\"advanced\":true,\"stepCompleted\":false,\"progressDelta\":20,\"feedback\":\"<=24字客观评语\",\"unlockedClue\":null}";

            if (track == LLMTrack.LocalHighFreq)
                TriggerLocalSlotProbeIfNeeded(ep);

            bool useLocalCacheHints = track == LLMTrack.LocalHighFreq && Volatile.Read(ref _localCacheHintsRejected) == 0;
            bool useSlot1 = useLocalCacheHints && Volatile.Read(ref _localSlotProbeState) == 2;

            string BuildEvalPayloadFor(string modelName, bool includeLocalHints, bool includeThinkingFalse) => JsonSerializer.Serialize(new
            {
                model = modelName,
                temperature = CrisisEvalTemperature,
                max_tokens = 220,
                // 多槽后端：将裁判钉在 slot 1 与主思考 slot 0 物理隔离；单槽后端：关闭 cache_prompt 避免顶掉主思考 KV 前缀缓存
                cache_prompt = includeLocalHints ? (bool?)useSlot1 : null,
                id_slot = includeLocalHints && useSlot1 ? (int?)1 : null,
                chat_template_kwargs = includeThinkingFalse ? new { enable_thinking = false } : null,
                messages = new object[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userJson }
                }
            }, CompactJsonOptions);

            string evalUrl = $"{ep.BaseUrl.TrimEnd('/')}/chat/completions";
            HttpResponseMessage? activeResp = null;
            HttpResponseMessage? retryResp = null;

            if (track == LLMTrack.CloudHighQuality)
            {
                var cloudEp = new LLMTrackEndpoint
                {
                    BaseUrl = ep.BaseUrl,
                    ApiKey = ep.ApiKey,
                    ApiKeys = ep.ApiKeys,
                    Model = ep.Model,
                    FallbackModels = ep.FallbackModels,
                    MaxRpmPerKey = ep.MaxRpmPerKey,
                    Timeout = TimeSpan.FromMilliseconds(Math.Min(ep.Timeout.TotalMilliseconds, 30000))
                };
                var outcome = await SendCloudWithFailoverAsync(
                    cloudEp,
                    evalUrl,
                    HttpCompletionOption.ResponseContentRead,
                    (m, thinkOff) => BuildEvalPayloadFor(m, includeLocalHints: false, thinkOff),
                    externalCt);
                activeResp = outcome.Response;
                if (activeResp == null) return null;
            }
            else
            {
                using var localCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                localCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(ep.Timeout.TotalMilliseconds, 30000)));
                async Task<HttpResponseMessage> SendEvalAsync(bool includeLocalHints)
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, evalUrl);
                    if (!string.IsNullOrWhiteSpace(ep.ApiKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey);
                    req.Content = new StringContent(BuildEvalPayloadFor(ep.Model, includeLocalHints, includeThinkingFalse: true), Encoding.UTF8, "application/json");
                    return await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, localCts.Token);
                }

                activeResp = await SendEvalAsync(useLocalCacheHints);
                if (useLocalCacheHints && ((int)activeResp.StatusCode is 400 or 422))
                {
                    Volatile.Write(ref _localCacheHintsRejected, 1);
                    activeResp.Dispose();
                    retryResp = await SendEvalAsync(includeLocalHints: false);
                    activeResp = retryResp;
                }
            }
            try
            {
                if (!activeResp.IsSuccessStatusCode) return null;

                string raw = await activeResp.Content.ReadAsStringAsync(externalCt);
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

                // 一致性护栏 1：若裁判评语明确判定为空喊/无法推进/零推进，绝不允许误给正增量
                if (ContainsHardRejection(feedback))
                {
                    advanced = false;
                    completed = false;
                    delta = 0;
                }
                // 一致性护栏 2：若裁判评语明确指出未协同/缺核心维度/未涉及目标，严禁误判 stepCompleted=true 并强制压低增量（<=5%）
                else if (ContainsUnfinishedNegation(feedback))
                {
                    completed = false;
                    delta = Math.Min(delta, 5);
                }

                string? unlocked = (advanced || completed) && root.TryGetProperty("unlockedClue", out var uc) && uc.ValueKind == JsonValueKind.String
                    ? (uc.GetString() ?? string.Empty).Trim()
                    : null;
                if (string.IsNullOrWhiteSpace(unlocked) || !CrisisSolutionPlan.IsCleanCrisisClue(unlocked))
                    unlocked = null;

                return new CrisisEvaluationResult(advanced, completed, delta, feedback, unlocked, matchedStep);
            }
            finally
            {
                if (retryResp != null && !ReferenceEquals(retryResp, activeResp))
                    retryResp.Dispose();
                activeResp.Dispose();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static bool ContainsUnfinishedNegation(string feedback)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return false;
        string[] negTokens =
        {
            "尚未", "未能", "未比对", "未定位", "未锁定", "未涉及", "未现场协同",
            "无现场同伴", "无现场协同", "未汇合", "但缺", "但未", "还需", "仍缺",
            "缺乏", "缺少", "不足以", "还差", "缺核心", "缺爆破", "缺装备", "缺配比"
        };
        for (int i = 0; i < negTokens.Length; i++)
            if (feedback.Contains(negTokens[i], StringComparison.Ordinal))
                return true;
        return false;
    }

    public static bool ContainsHardRejection(string feedback)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return false;
        string[] tokens = { "空喊", "无法推进", "零推进", "无实质推进" };
        for (int i = 0; i < tokens.Length; i++)
            if (feedback.Contains(tokens[i], StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// 后台一次性异步探测本地 llama.cpp / Strata 后端是否支持多槽隔离（GET /slots 返回数组长度 >= 2），
    /// 绝不阻塞当前请求；若支持则主思考固定 slot 0、危机裁判固定 slot 1，彻底防止裁判顶掉主思考 KV Prefix Cache。
    /// </summary>
    private void TriggerLocalSlotProbeIfNeeded(LLMTrackEndpoint ep)
    {
        if (Interlocked.CompareExchange(ref _localSlotProbeState, 1, 0) != 0)
            return;

        string baseUrl = (ep.BaseUrl ?? string.Empty).TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            Volatile.Write(ref _localSlotProbeState, -1);
            return;
        }
        string rootUrl = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? baseUrl[..^3]
            : baseUrl;

        _ = Task.Run(async () =>
        {
            try
            {
                using var probeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{rootUrl}/slots");
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, probeCts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(probeCts.Token);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() >= 2)
                    {
                        Volatile.Write(ref _localSlotProbeState, 2);
                        return;
                    }
                }
            }
            catch
            {
                // 静默回退单槽模式
            }
            Volatile.Write(ref _localSlotProbeState, -1);
        });
    }

    private static async Task<string> ReadSseContentAsync(
        HttpResponseMessage resp,
        int npcId,
        Action<int, string, string>? onStreamPartial,
        Action? onFirstToken,
        CancellationToken ct,
        SseUsageStats? usageStats = null)
    {
        var fullContent = new StringBuilder(512);
        var thinkFilter = new CloudApiKeyRing.StreamThinkingFilter();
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

            // OpenAI include_usage 末帧通常 choices 为 []，必须独立先提取 usage！
            if (usageStats != null)
                TryExtractUsageFromJson(data, usageStats);

            if (TryExtractSseDeltaContent(data, out string rawDelta) && !string.IsNullOrEmpty(rawDelta))
            {
                // 流式剥离 <think>...</think>（兼容跨 chunk 标签拆分），绝不污染 JSON 提取或气泡
                string delta = thinkFilter.Push(rawDelta);
                if (string.IsNullOrEmpty(delta)) continue;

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

        string tail = thinkFilter.FlushRemaining();
        if (!string.IsNullOrEmpty(tail))
            fullContent.Append(tail);
        return CloudApiKeyRing.StripThinkingBlocks(fullContent.ToString());
    }

    public static string ParseSseRawText(string rawSseText, int npcId, Action<int, string, string>? onStreamPartial, SseUsageStats? usageStats = null)
    {
        var sb = new StringBuilder(512);
        var thinkFilter = new CloudApiKeyRing.StreamThinkingFilter();
        string lastSpeech = string.Empty, lastMono = string.Empty;
        using var sr = new StringReader(rawSseText);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line.Length > 5 ? line[5..].Trim() : string.Empty;
            if (string.IsNullOrEmpty(data) || data == "[DONE]") break;
            if (usageStats != null)
                TryExtractUsageFromJson(data, usageStats);
            if (TryExtractSseDeltaContent(data, out string rawDelta) && !string.IsNullOrEmpty(rawDelta))
            {
                string delta = thinkFilter.Push(rawDelta);
                if (string.IsNullOrEmpty(delta)) continue;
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
        string tail = thinkFilter.FlushRemaining();
        if (!string.IsNullOrEmpty(tail))
            sb.Append(tail);
        return CloudApiKeyRing.StripThinkingBlocks(sb.ToString());
    }

    /// <summary>
    /// 从 OpenAI 兼容响应或 SSE 尾帧解析真实 usage（兼容 prompt_tokens_details.cached_tokens 与 DeepSeek prompt_cache_hit_tokens）
    /// </summary>
    public static bool TryExtractUsageFromJson(string json, SseUsageStats stats)
    {
        if (string.IsNullOrWhiteSpace(json) || json.IndexOf("\"usage\"", StringComparison.Ordinal) < 0)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                return false;

            bool updated = false;
            if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out int ptv) && ptv > 0)
            {
                stats.InputTokens = ptv;
                updated = true;
            }
            if (usage.TryGetProperty("completion_tokens", out var ctEl) && ctEl.TryGetInt32(out int ctv) && ctv > 0)
            {
                stats.OutputTokens = ctv;
                updated = true;
            }
            if (usage.TryGetProperty("prompt_tokens_details", out var ptd) && ptd.ValueKind == JsonValueKind.Object
                && ptd.TryGetProperty("cached_tokens", out var cachedEl) && cachedEl.TryGetInt32(out int cachedVal) && cachedVal >= 0)
            {
                stats.CachedTokens = cachedVal;
                updated = true;
            }
            else if (usage.TryGetProperty("prompt_cache_hit_tokens", out var dsCached) && dsCached.TryGetInt32(out int dsCachedVal) && dsCachedVal >= 0)
            {
                stats.CachedTokens = dsCachedVal;
                updated = true;
            }
            return updated;
        }
        catch (JsonException)
        {
            return false;
        }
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
        string raw = contentElem.GetString() ?? string.Empty;
        // 自动忽略 message.reasoning_content 并剥离正文中的 <think>...</think> 推理块
        return CloudApiKeyRing.StripThinkingBlocks(raw);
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

            // 解析公开质询/公决指控（accuseNpcId + accuseReason，<=24字）
            int? accuseTargetNpcId = TryGetInt(item, "accuseNpcId", out int accId) && accId >= 0 && accId != id ? accId : null;
            string accuseReason = item.TryGetProperty("accuseReason", out var arEl) && arEl.ValueKind == JsonValueKind.String
                ? (arEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            if (accuseReason.Length > 24)
                accuseReason = accuseReason[..24];

            // 解析暗流破坏指令（sabotageAction；兼容 type/action/kind、targetNpcId/targetId、fakeClue/clue 等大小写/别名；引擎层硬校验仅真实内奸可执行）
            SabotageActionOrder? sabotageOrder = null;
            if (item.TryGetProperty("sabotageAction", out var sabEl) && sabEl.ValueKind == JsonValueKind.Object)
            {
                string rawSabType = string.Empty;
                foreach (string typeKey in new[] { "type", "action", "kind", "sabotageType" })
                {
                    if (sabEl.TryGetProperty(typeKey, out var sabTypeEl) && sabTypeEl.ValueKind == JsonValueKind.String)
                    {
                        rawSabType = (sabTypeEl.GetString() ?? string.Empty).Trim();
                        if (!string.IsNullOrEmpty(rawSabType)) break;
                    }
                }
                string normType = rawSabType.ToLowerInvariant().Replace("-", "_", StringComparison.Ordinal).Replace(" ", "_", StringComparison.Ordinal);
                SabotageKind? parsedSabKind = normType switch
                {
                    "poison_clue" or "poisonclue" or "fake_clue" or "plant_fake_clue" => SabotageKind.PoisonClue,
                    "sabotage_progress" or "sabotageprogress" or "delay_progress" or "regress_progress" => SabotageKind.SabotageProgress,
                    "damage_tool" or "damagetool" or "steal_tool" or "break_tool" => SabotageKind.DamageTool,
                    "sabotage_helipad" or "sabotagehelipad" or "drain_fuel" or "drain_helipad" => SabotageKind.SabotageHelipad,
                    "ignite_distraction" or "ignitedistraction" or "ignite" or "arson" => SabotageKind.IgniteDistraction,
                    _ => null
                };
                if (parsedSabKind.HasValue)
                {
                    int? sabTarget = null;
                    if (TryGetInt(sabEl, "targetNpcId", out int stId) && stId >= 0 && stId != id) sabTarget = stId;
                    else if (TryGetInt(sabEl, "targetId", out int stId2) && stId2 >= 0 && stId2 != id) sabTarget = stId2;

                    string fakeClue = string.Empty;
                    foreach (string fcKey in new[] { "fakeClue", "clue", "fake_clue" })
                    {
                        if (sabEl.TryGetProperty(fcKey, out var fcEl) && fcEl.ValueKind == JsonValueKind.String)
                        {
                            fakeClue = (fcEl.GetString() ?? string.Empty).Trim();
                            if (!string.IsNullOrEmpty(fakeClue)) break;
                        }
                    }
                    string sabReason = string.Empty;
                    foreach (string srKey in new[] { "reason", "note", "motive" })
                    {
                        if (sabEl.TryGetProperty(srKey, out var srEl) && srEl.ValueKind == JsonValueKind.String)
                        {
                            sabReason = (srEl.GetString() ?? string.Empty).Trim();
                            if (!string.IsNullOrEmpty(sabReason)) break;
                        }
                    }
                    if (fakeClue.Length > 48)
                        fakeClue = fakeClue[..48];
                    if (sabReason.Length > 36)
                        sabReason = sabReason[..36];
                    sabotageOrder = new SabotageActionOrder(parsedSabKind.Value, sabTarget, fakeClue, sabReason);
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
                LegacyOrder = legacyOrder,
                SabotageOrder = sabotageOrder,
                AccuseTargetNpcId = accuseTargetNpcId,
                AccuseReason = accuseReason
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

    /// <summary>
    /// P2 零扣时赛事解说短句生成（仅复用云端 CloudApiKeyRing 与独立超短 System Prompt；
    /// 严禁触碰 StaticSingleStreamingSystemPrompt，失败时返回 null 交由调用方静默降级为规则模板旁白）
    /// </summary>
    public async Task<string?> GenerateBroadcastCommentaryAsync(
        string l0Summary,
        IReadOnlyList<string> recentEvents,
        bool bilingual = false,
        LLMTrack track = LLMTrack.CloudHighQuality,
        CancellationToken externalCt = default)
    {
        if (track != LLMTrack.CloudHighQuality) return null;
        if (string.IsNullOrWhiteSpace(_cloud.BaseUrl) || !_cloudKeyRing.HasAnyKey) return null;

        try
        {
            string sysPrompt = bilingual
                ? "你是灾难题材AI社会沙盒直播间的赛事解说员。仅根据提供的客观局势用1句极具画面感的中文解说（<=26字），并在换行后附极短英文（<=12词）。严禁编造不存在的事件或剧透隐藏内奸真凶。"
                : "你是灾难题材AI社会沙盒直播间的赛事解说员。仅根据提供的客观局势用1句极具画面感、紧张克制的中文旁白（<=28字）。严禁编造不存在的事件或剧透隐藏内奸真凶。";

            string userJson = JsonSerializer.Serialize(new
            {
                state = l0Summary,
                events = recentEvents.Take(3).ToArray()
            }, CompactJsonOptions);

            string BuildPayload(string modelName, bool includeThinkingFalse) => JsonSerializer.Serialize(new
            {
                model = modelName,
                temperature = 0.65,
                max_tokens = 120,
                chat_template_kwargs = includeThinkingFalse ? new { enable_thinking = false } : null,
                messages = new object[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userJson }
                }
            }, CompactJsonOptions);

            string url = $"{_cloud.BaseUrl.TrimEnd('/')}/chat/completions";
            var cloudEp = new LLMTrackEndpoint
            {
                BaseUrl = _cloud.BaseUrl,
                ApiKey = _cloud.ApiKey,
                ApiKeys = _cloud.ApiKeys,
                Model = _cloud.Model,
                FallbackModels = _cloud.FallbackModels,
                MaxRpmPerKey = _cloud.MaxRpmPerKey,
                Timeout = TimeSpan.FromMilliseconds(Math.Min(_cloud.Timeout.TotalMilliseconds, 18000))
            };

            var outcome = await SendCloudWithFailoverAsync(cloudEp, url, HttpCompletionOption.ResponseContentRead, BuildPayload, externalCt);
            using var resp = outcome.Response;
            if (resp == null || !resp.IsSuccessStatusCode) return null;
            string raw = await resp.Content.ReadAsStringAsync(externalCt);
            string text = ExtractMessageContentFromNonStream(raw).Trim().Trim('"', '「', '」', '`');
            if (string.IsNullOrWhiteSpace(text)) return null;
            return text.Length > 110 ? text[..110] : text;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }
}
