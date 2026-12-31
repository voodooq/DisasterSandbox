namespace Core.LLMBridge;

/// <summary>
/// 单个可用的 AI 决策大脑下拉选项（严格依据当前启动 .bat / 环境变量动态生成，绝不列出未配置的模型）
/// </summary>
public sealed record LlmPresetOption(
    string DisplayLabel,
    LLMRunMode Mode,
    string? CloudModelOverride = null,
    int? CloudTimeoutMs = null);

/// <summary>
/// 根据启动脚本（.bat / .command）注入的环境变量动态解析可用模型列表与自适应开局预热目标人数：
/// - 仅配置本地大模型时（如 AtomicChat / Ollama / Strata），绝不列出未配置的 Gemini 或其他云端模型；
/// - 仅配置云端 API 时，仅列出当前 .bat 实际配置的云端模型（支持 LLM_CLOUD_MODEL / LLM_CLOUD_MODELS / GEMINI_API_KEY）；
/// - 末尾始终保留「离线演示台词 (Mock)」兜底，确保无网或未启动本地引擎时仍可体验。
/// </summary>
public static class LlmRuntimeOptionResolver
{
    public const double DefaultLiveThoughtIntervalSec = 5.0;
    public const float PostDisasterMinSimHoursPerMinute = 1.0f;
    public const float PostDisasterTargetSimHoursPerMinute = 1.2f;
    public const float PostDisasterMaxSimHoursPerMinute = 1.5f;

    /// <summary>
    /// 计算灾爆后（T &lt;= 0）真实物理推进速率（单位：模拟小时/秒），严格钳制在 ~1.0–1.5 模拟小时/现实分钟，
    /// 确保灾爆高潮戏至少持续 3–5 分钟，绝不因灾前倍速或高速云端 API 导致 13 秒闪现团灭。
    /// </summary>
    public static float ComputePostDisasterSimHoursPerSec(float requestedHoursPerMin = PostDisasterTargetSimHoursPerMinute)
    {
        float clampedPerMin = Math.Clamp(requestedHoursPerMin, PostDisasterMinSimHoursPerMinute, PostDisasterMaxSimHoursPerMinute);
        return clampedPerMin / 60.0f;
    }

    /// <summary>
    /// 解析直播观演思考节拍（秒/次）：
    /// - 直播云端默认 5.0s（24 人局 ~10min、50 人局 ~12.5min 灾前节奏，避免 3 分钟速通空烧 API）；
    /// - 支持环境变量 LLM_LIVE_THOUGHT_INTERVAL_SEC 覆盖；
    /// - 非直播科研速测模式仍可选择不限速（0s）。
    /// </summary>
    public static double ResolveLiveThoughtIntervalSeconds(bool isLiveMode, bool isCloudMode, string? envOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(envOverride)
            && double.TryParse(envOverride.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
        {
            return Math.Clamp(parsed, 0.0, 60.0);
        }
        return (isLiveMode || isCloudMode) ? DefaultLiveThoughtIntervalSec : 0.0;
    }

    /// <summary>
    /// 估算指定人口与节拍下的灾前现实分钟数（便于验收 10~16 分钟黄金观演节奏）
    /// </summary>
    public static double ComputeEstimatedPreDisasterMinutes(int populationCount, double intervalSec)
    {
        int budget = ComputePreDisasterThoughtBudget(populationCount);
        double effectiveSec = Math.Max(0.5, intervalSec);
        return (budget * effectiveSec) / 60.0;
    }

    public static List<LlmPresetOption> BuildFromCurrentEnvironment() =>
        BuildFromEnvironment(
            localBaseUrl: Environment.GetEnvironmentVariable("LLM_LOCAL_BASE_URL"),
            localModel: Environment.GetEnvironmentVariable("LLM_LOCAL_MODEL"),
            cloudApiKey: Environment.GetEnvironmentVariable("LLM_CLOUD_API_KEY"),
            geminiApiKey: Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
            cloudBaseUrl: Environment.GetEnvironmentVariable("LLM_CLOUD_BASE_URL"),
            cloudModel: Environment.GetEnvironmentVariable("LLM_CLOUD_MODEL"),
            cloudModelsCsv: Environment.GetEnvironmentVariable("LLM_CLOUD_MODELS"),
            cloudApiKeysCsv: Environment.GetEnvironmentVariable("LLM_CLOUD_API_KEYS"));

    public static List<LlmPresetOption> BuildFromEnvironment(
        string? localBaseUrl,
        string? localModel,
        string? cloudApiKey,
        string? geminiApiKey,
        string? cloudBaseUrl,
        string? cloudModel,
        string? cloudModelsCsv = null,
        string? cloudApiKeysCsv = null)
    {
        var list = new List<LlmPresetOption>(4);
        bool hasLocal = !string.IsNullOrWhiteSpace(localBaseUrl) || !string.IsNullOrWhiteSpace(localModel);
        bool hasCloudKey = !string.IsNullOrWhiteSpace(cloudApiKey) || !string.IsNullOrWhiteSpace(cloudApiKeysCsv);
        bool hasGeminiKey = !string.IsNullOrWhiteSpace(geminiApiKey);
        bool hasCloud = hasCloudKey || hasGeminiKey;

        // 1. 本地大模型选项：仅当 .bat 配置了本地变量，或既未配本地也未配云端（默认本机 Ollama 入口）时列出
        if (hasLocal || !hasCloud)
        {
            string rawModel = !string.IsNullOrWhiteSpace(localModel) ? localModel.Trim() : "本地大模型";
            string shortLabel = ShortenModelDisplayName(rawModel);
            list.Add(new LlmPresetOption($"本地 ({shortLabel})", LLMRunMode.LocalOllama));
        }

        // 2. 云端模型选项：仅当配置了有效 API Key 时列出，且严格匹配 .bat 指定的模型名，不塞入未配置的模型！
        if (hasCloud)
        {
            var explicitModels = ParseExplicitCloudModels(cloudModelsCsv, cloudModel);
            if (explicitModels.Count > 0)
            {
                bool isNvidia = !string.IsNullOrWhiteSpace(cloudBaseUrl)
                    && cloudBaseUrl.Contains("nvidia.com", StringComparison.OrdinalIgnoreCase);
                string prefix = isNvidia ? "云端 NIM" : "云端";
                for (int i = 0; i < explicitModels.Count; i++)
                {
                    string m = explicitModels[i];
                    list.Add(new LlmPresetOption(
                        $"{prefix} ({ShortenModelDisplayName(m)})",
                        LLMRunMode.CloudApi,
                        CloudModelOverride: m,
                        CloudTimeoutMs: null));
                }
            }
            else if (hasGeminiKey && (string.IsNullOrWhiteSpace(cloudBaseUrl) || cloudBaseUrl.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase)))
            {
                // 纯 GEMINI_API_KEY 启动且未显式指定 LLM_CLOUD_MODEL 时，列出 Gemini 默认可用项
                list.Add(new LlmPresetOption("云端 Gemini 3.5 Flash-Lite", LLMRunMode.CloudApi, "gemini-3.5-flash-lite", 12000));
                list.Add(new LlmPresetOption("云端 Gemini 3.1 Flash-Lite", LLMRunMode.CloudApi, "gemini-3.1-flash-lite", 12000));
            }
            else
            {
                list.Add(new LlmPresetOption("云端 API (环境默认)", LLMRunMode.CloudApi, CloudModelOverride: null, CloudTimeoutMs: null));
            }
        }

        // 3. 始终保留离线演示兜底项
        list.Add(new LlmPresetOption("离线演示台词 (Mock)", LLMRunMode.DemoMock));
        return list;
    }

    /// <summary>
    /// 方案 A 自适应开局 Loading 预热觉醒目标人数：
    /// - 本地大模型与云端在线 API 统一为 8 人（优先唤醒手持真实有效线索的核心人物，进场节奏快且杜绝在预热冻结期过度推进）；
    /// - 离线演示（Mock）：0 人（秒进不阻塞）
    /// </summary>
    public static int GetRecommendedPreloadAwakenTarget(LLMRunMode mode, int populationCount)
    {
        int pop = Math.Max(0, populationCount);
        return mode switch
        {
            LLMRunMode.DemoMock => 0,
            _                   => Math.Min(8, pop)
        };
    }

    /// <summary>
    /// 方案 2 平衡档灾前统一认知配额总思考次数（与 SimulationEngine 共用同一套公式与 PRE_DISASTER_THOUGHT_BUDGET 覆盖规则，零漂移）
    /// </summary>
    public static int ComputePreDisasterThoughtBudget(int populationCount, bool povEnabled = false, int? manualOverride = null) =>
        Core.Simulation.SimulationEngine.ComputePreDisasterThoughtBudget(populationCount, povEnabled, manualOverride);

    /// <summary>
    /// 计算在认知配额双轨时钟下，灾前每完成 1 次主思考应推进的固定逻辑小时增量（Δh）
    /// </summary>
    public static float ComputeThoughtDeltaHours(float countdownHours, int populationCount, bool povEnabled = false, int? manualOverride = null)
    {
        int budget = ComputePreDisasterThoughtBudget(populationCount, povEnabled, manualOverride);
        return MathF.Max(0.01f, countdownHours / budget);
    }

    /// <summary>
    /// 计算灾前等待思考期间 3D 人车柔和移动速度倍率（防止本地慢模型等思考时画面冻住，同时避免等 20s 时人物狂奔穿城）
    /// </summary>
    public static float ComputePreDisasterVisualMoveScale(LLMRunMode mode, double observedLatencySec)
    {
        if (mode == LLMRunMode.DemoMock) return 1.0f;
        if (mode == LLMRunMode.CloudApi) return 1.0f;
        double lat = observedLatencySec > 0.25 ? observedLatencySec : 10.0;
        // 本地 10s/次约 0.55x，18s/次约 0.42x，下限保底 0.35x 绝不冻结全图
        return (float)Math.Clamp(6.0 / lat, 0.35, 0.85);
    }

    /// <summary>
    /// 在线高速 API vs 本地慢速大模型「统一认知密度自适应时钟流速」：
    /// 作为灾爆后真实物理时钟与旧调用兼容入口；灾前阶段主循环已升级为严格按思考配额 Δh 步进。
    /// </summary>
    public static float ComputeAdaptiveSimHoursPerSec(
        LLMRunMode mode,
        double observedLatencySec,
        double minRequestIntervalSec,
        int populationCount,
        bool hasPendingAwakening)
    {
        if (mode == LLMRunMode.DemoMock)
            return 1f / 10f; // 离线演示沿用标准 10s = 1h

        double defaultLatency = mode == LLMRunMode.CloudApi ? 1.5 : 10.0;
        double latency = observedLatencySec > 0.25 ? observedLatencySec : defaultLatency;
        double effectiveCycleSec = Math.Clamp(Math.Max(latency, minRequestIntervalSec), 1.0, 22.0);

        // 目标认知密度：24 人约 8 次/模拟小时（每 3h 全城完整深思一轮），50 人按人数平滑放大至 ~13 次/模拟小时
        double targetThoughtsPerSimHour = Math.Clamp(populationCount / 3.0, 8.0, 14.0);
        double desiredHoursPerSec = 1.0 / (effectiveCycleSec * targetThoughtsPerSimHour);

        // 限幅：最慢 56s=1h 照顾极慢本地卡（绝不拖成蜗牛），最快 11s=1h 既让高速云端不白嫖外挂，又保证 3D 行车/步行物理运动从容顺滑！
        float clamped = (float)Math.Clamp(desiredHoursPerSec, 1.0 / 56.0, 1.0 / 11.0);

        // 仅本地慢速模型在灾前仍有未觉醒灵魂积压时给 0.80x 温和护航；高速云端绝不叠乘慢放外挂！
        if (mode == LLMRunMode.LocalOllama && hasPendingAwakening)
            clamped = MathF.Max(1f / 62f, clamped * 0.80f);

        return clamped;
    }

    private static List<string> ParseExplicitCloudModels(string? csv, string? single)
    {
        var result = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(single))
        {
            string s = single.Trim();
            if (seen.Add(s)) result.Add(s);
        }

        if (!string.IsNullOrWhiteSpace(csv))
        {
            var parts = csv.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                if (!string.IsNullOrWhiteSpace(p) && seen.Add(p))
                    result.Add(p);
            }
        }
        return result;
    }

    public static string ShortenModelDisplayName(string rawModel)
    {
        if (string.IsNullOrWhiteSpace(rawModel)) return "默认模型";
        string s = rawModel.Trim();
        int slash = s.LastIndexOf('/');
        if (slash >= 0 && slash < s.Length - 1)
            s = s[(slash + 1)..];
        if (s.Length > 34)
            s = s[..31] + "...";
        return s;
    }
}
