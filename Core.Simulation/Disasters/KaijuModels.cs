using System.Text.Json.Serialization;

namespace Core.Simulation.Disasters;

public enum KaijuArchetypeId : byte
{
    BreathTitan = 0,       // 深海核能巨蜥（50m，东南海湾登岸，主干道推进 + 1.0h 蓄力直线吐息）
    ApexBrawler = 1,       // 泰坦巨猿（42m，西北岩山跃下，跨街区跳跃 + 砸地 + 抛掷巨石）
    SkySovereign = 2,      // 灾厄翼皇（翼展62m，空中巡航，俯冲狂风助火 + 停机坪制空封锁）
    SubterraneanWorm = 3,  // 地脉钻地兽（46m，地下潜行留隆起预警，定点破土专克防空洞）
    BroodMatriarch = 4     // 深渊母巢兽（35m，毒雾扩散 + 孵化 2.5m 速攻子体）
}

public enum KaijuBehaviorState : byte
{
    Approaching = 0,
    Patrolling = 1,
    Charging = 2,
    Attacking = 3,
    Burrowing = 4,
    Surfacing = 5,
    BlockadingHelipad = 6,
    Retreating = 7
}

public enum KaijuAnimSlot : byte
{
    Idle = 0,
    Move = 1,
    Attack = 2,
    Death = 3
}

public enum KaijuEventKind : byte
{
    Spawn = 0,
    Ability = 1,
    Retreat = 2
}

/// <summary>
/// 怪兽原型静态规格（数据驱动，同时支撑 C# 仿真物理与 Godot 4 热插拔加载器）
/// </summary>
public sealed record KaijuArchetypeSpec(
    KaijuArchetypeId Id,
    string DisplayName,
    string ShortTag,
    string DefaultModelStem,
    string? MinionModelStem,
    float TargetHeightMeters,
    float WingspanMeters,
    float BaseSpeedMps,
    float CollisionRadiusMeters,
    float ChargeHoursRequired,
    float AbilityCooldownSec,
    string TintHex,
    string AccentEmissionHex,
    string DeathCauseLabel,
    string BriefDescription)
{
    public static readonly IReadOnlyList<KaijuArchetypeSpec> All = new KaijuArchetypeSpec[]
    {
        new(
            KaijuArchetypeId.BreathTitan,
            "深海核能巨蜥", "核能巨蜥",
            "Big/Dino", null,
            TargetHeightMeters: 50f, WingspanMeters: 0f,
            BaseSpeedMps: 3.4f, CollisionRadiusMeters: 11f,
            ChargeHoursRequired: 1.0f, AbilityCooldownSec: 12.0f,
            TintHex: "#3C5E5A", AccentEmissionHex: "#26E6FF",
            DeathCauseLabel: "核能巨蜥吐息与践踏",
            BriefDescription: "自东南海湾破水登岸沿主干道推进，踏毁车辆并周期蓄力释放直线高热吐息引燃街区"),
        new(
            KaijuArchetypeId.ApexBrawler,
            "泰坦巨猿", "泰坦巨猿",
            "Big/Yeti", null,
            TargetHeightMeters: 42f, WingspanMeters: 0f,
            BaseSpeedMps: 5.2f, CollisionRadiusMeters: 9.5f,
            ChargeHoursRequired: 0.45f, AbilityCooldownSec: 8.5f,
            TintHex: "#6E5A4F", AccentEmissionHex: "#FF8C32",
            DeathCauseLabel: "泰坦巨猿砸地与抛石",
            BriefDescription: "从西北岩山跃下无视堵车跨街区跳跃，近身震荡砸地并远距离抛掷巨石砸向人群与掩体"),
        new(
            KaijuArchetypeId.SkySovereign,
            "灾厄翼皇", "灾厄翼皇",
            "Flying/Dragon_Evolved", null,
            TargetHeightMeters: 38f, WingspanMeters: 62f,
            BaseSpeedMps: 7.4f, CollisionRadiusMeters: 10f,
            ChargeHoursRequired: 0.55f, AbilityCooldownSec: 9.5f,
            TintHex: "#4F3B5E", AccentEmissionHex: "#FF4D6D",
            DeathCauseLabel: "灾厄翼皇俯冲风暴",
            BriefDescription: "空中无视地形巡航俯冲助推火势；盘旋东北停机坪上空时实施制空封锁，强行起飞极易坠毁"),
        new(
            KaijuArchetypeId.SubterraneanWorm,
            "地脉钻地兽", "钻地兽",
            "Flying/Squidle", null,
            TargetHeightMeters: 46f, WingspanMeters: 0f,
            BaseSpeedMps: 4.5f, CollisionRadiusMeters: 10f,
            ChargeHoursRequired: 0.65f, AbilityCooldownSec: 11.0f,
            TintHex: "#5E4D3E", AccentEmissionHex: "#EAB308",
            DeathCauseLabel: "地脉钻地兽破土吞噬",
            BriefDescription: "地下潜行并在地表留震动隆起预警，定点破土重创防空洞掩体与核心据点"),
        new(
            KaijuArchetypeId.BroodMatriarch,
            "深渊母巢兽", "母巢兽",
            "Flying/Armabee_Evolved", "Flying/Armabee",
            TargetHeightMeters: 35f, WingspanMeters: 0f,
            BaseSpeedMps: 3.1f, CollisionRadiusMeters: 9f,
            ChargeHoursRequired: 0.50f, AbilityCooldownSec: 10.5f,
            TintHex: "#4A5A3A", AccentEmissionHex: "#A3E635",
            DeathCauseLabel: "母巢毒雾与子体袭击",
            BriefDescription: "本体持续释放局部毒雾，周期孵化 2.5m 高速子体追猎露天市民")
    };

    public static readonly (KaijuArchetypeId Primary, KaijuArchetypeId Secondary, string ComboLabel)[] ComplementaryDualPairs =
    {
        (KaijuArchetypeId.BreathTitan, KaijuArchetypeId.SkySovereign, "海空夹击"),
        (KaijuArchetypeId.SubterraneanWorm, KaijuArchetypeId.SkySovereign, "地空联动"),
        (KaijuArchetypeId.BreathTitan, KaijuArchetypeId.SubterraneanWorm, "海地合围"),
        (KaijuArchetypeId.ApexBrawler, KaijuArchetypeId.BroodMatriarch, "陆潮压境")
    };

    public static KaijuArchetypeSpec Get(KaijuArchetypeId id) => All[(int)id];
}

/// <summary>
/// 母巢兽孵化的 2.5m 小型速攻子体（复用轻量实体追踪露天活人）
/// </summary>
public sealed class KaijuMinionEntity
{
    public int Id { get; init; }
    public int ParentKaijuId { get; init; }
    public float X { get; set; }
    public float Z { get; set; }
    public float HeadingX { get; set; } = 1f;
    public float HeadingZ { get; set; }
    public float AttackCooldownSec { get; set; }
    public float LifetimeSec { get; set; } = 55f;
    public float ScaleHeightMeters { get; init; } = 2.5f;
    public bool IsAlive { get; set; } = true;
}

/// <summary>
/// 单头怪兽的实时物理仿真状态（纯 C#，零 Godot 依赖）
/// </summary>
public sealed class KaijuEntity
{
    public int Id { get; init; }
    public KaijuArchetypeId ArchetypeId { get; init; }
    public KaijuArchetypeSpec Spec { get; init; } = KaijuArchetypeSpec.Get(KaijuArchetypeId.BreathTitan);

    public float X { get; set; }
    public float YOffsetMeters { get; set; } // 飞行高度 / 跳跃高度 / 钻地埋深（负值）
    public float Z { get; set; }
    public float HeadingX { get; set; } = -0.707f;
    public float HeadingZ { get; set; } = -0.707f;
    public float TargetX { get; set; }
    public float TargetZ { get; set; }

    public KaijuBehaviorState State { get; set; } = KaijuBehaviorState.Approaching;
    public float AbilityCooldownSec { get; set; } = 6f;
    public float ChargeProgress { get; set; }       // [0, 1] 蓄力进度，驱动表现层 ACES Bloom 与预警浮牌
    public float ChargeElapsedHours { get; set; }
    public float StateTimerSec { get; set; }
    public bool IsInWater { get; set; }
    public bool HasEnteredShore { get; set; }
    public bool IsPrecursorShadow { get; set; } // T-12h~T-0h 灾前外围阴影前兆游弋（零伤人、不毁路）
    public bool IsAwaitingStaggeredOnset { get; set; } // Ⅳ 级双兽第 2 只等待 18-22s 错峰登场（暂隐零伤人）
    public float SuppressRemainingSec { get; set; } // P3 蓝方高频干扰弹压制移速剩余时间
    public bool IsRetreating { get; set; }
    public bool HasCompletedRetreat { get; set; }
    public bool IsBlockingHelipad { get; set; }

    // 直线吐息射线终末点（用于表现层绘制核能吐息与沿线弹坑）
    public bool BreathBeamActive { get; set; }
    public float BreathBeamTimerSec { get; set; }
    public float BreathEndX { get; set; }
    public float BreathEndZ { get; set; }

    // 跳跃起点/终点（用于泰坦巨猿抛物线跨街区跳跃）
    public bool IsLeaping { get; set; }
    public float LeapStartX { get; set; }
    public float LeapStartZ { get; set; }
    public float LeapProgress { get; set; }

    public string ActiveWarningText { get; set; } = string.Empty;
    public float StompAccumSec { get; set; }
    public float RoarFlashTimerSec { get; set; }

    public KaijuAnimSlot DesiredAnimSlot =>
        State == KaijuBehaviorState.Retreating ? KaijuAnimSlot.Move
        : (State == KaijuBehaviorState.Attacking || BreathBeamActive ? KaijuAnimSlot.Attack
        : (State == KaijuBehaviorState.Charging ? KaijuAnimSlot.Attack
        : KaijuAnimSlot.Move));
}

/// <summary>
/// 怪兽关键里程碑事件（供 SimulationEngine 消费写入 JSONL 黑匣子、BroadcastEventBus 与广场快讯）
/// </summary>
public readonly record struct KaijuTelemetryEvent(
    KaijuEventKind Kind,
    int KaijuId,
    string ArchetypeName,
    string Detail,
    float WorldX,
    float WorldZ,
    bool IsCritical);

/// <summary>
/// 外置 kaiju_roster.json 热插拔映射配置项
/// </summary>
public sealed class KaijuRosterEntry
{
    [JsonPropertyName("archetype")]
    public string Archetype { get; set; } = string.Empty;
    [JsonPropertyName("modelFile")]
    public string ModelFile { get; set; } = string.Empty;
    [JsonPropertyName("minionModelFile")]
    public string? MinionModelFile { get; set; }
    [JsonPropertyName("targetHeightMeters")]
    public float TargetHeightMeters { get; set; } = 42f;
    [JsonPropertyName("tintHex")]
    public string TintHex { get; set; } = "#5A5A5A";
    [JsonPropertyName("accentEmissionHex")]
    public string AccentEmissionHex { get; set; } = "#FF8C32";
}

public sealed class KaijuRosterConfig
{
    [JsonPropertyName("roster")]
    public List<KaijuRosterEntry> Roster { get; set; } = new();
}

/// <summary>
/// Quaternius Ultimate Monsters 动画剪辑名关键词模糊映射器（纯 C#，便于单测验证）
/// </summary>
public static class KaijuAnimationMatcher
{
    private static readonly Dictionary<KaijuAnimSlot, string[]> SlotKeywords = new()
    {
        [KaijuAnimSlot.Idle]   = new[] { "idle", "stand", "wait", "breath" },
        [KaijuAnimSlot.Move]   = new[] { "walk", "run", "fly", "move", "slither", "glide" },
        [KaijuAnimSlot.Attack] = new[] { "bite", "punch", "headbutt", "attack", "roar", "stomp", "claw", "spit" },
        [KaijuAnimSlot.Death]  = new[] { "death", "die", "dead", "fall", "collapse" }
    };

    public static string? MatchClipName(IEnumerable<string>? clipNames, KaijuAnimSlot slot)
    {
        if (clipNames == null) return null;
        var list = clipNames as IList<string> ?? clipNames.ToList();
        if (list.Count == 0) return null;

        if (SlotKeywords.TryGetValue(slot, out string[]? keywords))
        {
            for (int k = 0; k < keywords.Length; k++)
            {
                string kw = keywords[k];
                for (int i = 0; i < list.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(list[i]) && list[i].Contains(kw, StringComparison.OrdinalIgnoreCase))
                        return list[i];
                }
            }
        }

        // 回退至任意非 RESET 的首段剪辑
        for (int i = 0; i < list.Count; i++)
            if (!string.IsNullOrWhiteSpace(list[i]) && !list[i].Equals("RESET", StringComparison.OrdinalIgnoreCase))
                return list[i];
        return null;
    }
}

/// <summary>
/// 怪兽模型子目录相对路径解析器（纯 C#，便于单测验证）：
/// 优先匹配配置的相对路径；若仅提供文件名或未找到，按 Big/ -> Flying/ -> 根目录 -> Blob/ 顺序回退，
/// 彻底避免误取到 Blob/ 下矮胖同名版本（如 Blob/Yeti.gltf）。
/// </summary>
public static class KaijuModelPathResolver
{
    public static readonly string[] PreferredSubdirectories = { "Big", "Flying", "", "Blob" };
    private static readonly string[] SupportedExtensions = { ".gltf", ".glb" };

    public static string NormalizeRelativePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;
        string cleaned = rawPath.Trim().Replace('\\', '/').TrimStart('/');
        // 拒绝任何上级目录穿越段
        var segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s != "." && s != "..")
            .ToArray();
        return string.Join('/', segments);
    }

    public static List<string> BuildCandidateRelativePaths(string rawModelFile, string[]? customPriorityDirs = null)
    {
        var results = new List<string>(16);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddWithExtSwap(string relBase)
        {
            if (string.IsNullOrWhiteSpace(relBase)) return;
            string ext = Path.GetExtension(relBase);
            string stem = string.IsNullOrEmpty(ext) ? relBase : relBase[..^ext.Length];

            // 若原始条目自带支持后缀，优先保留原始后缀再尝试另一后缀
            if (ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase) || ext.Equals(".glb", StringComparison.OrdinalIgnoreCase))
            {
                if (seen.Add(stem + ext.ToLowerInvariant()))
                    results.Add(stem + ext.ToLowerInvariant());
                string altExt = ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase) ? ".glb" : ".gltf";
                if (seen.Add(stem + altExt))
                    results.Add(stem + altExt);
            }
            else
            {
                for (int e = 0; e < SupportedExtensions.Length; e++)
                {
                    string p = stem + SupportedExtensions[e];
                    if (seen.Add(p)) results.Add(p);
                }
            }
        }

        string norm = NormalizeRelativePath(rawModelFile);
        if (string.IsNullOrEmpty(norm)) return results;

        // 1. 首选配置的精确相对路径（例如 Big/Dino.gltf、Flying/Dragon_Evolved.gltf）
        AddWithExtSwap(norm);

        // 2. 按 Big/ -> Flying/ -> 根目录 -> Blob/ 优先级回退同名模型（严禁让 Blob/ 抢在 Big/ 或 Flying/ 前面）
        string fileNameOnly = Path.GetFileName(norm);
        var dirs = customPriorityDirs ?? PreferredSubdirectories;
        for (int i = 0; i < dirs.Length; i++)
        {
            string dir = dirs[i].Trim().Trim('/');
            string rel = string.IsNullOrEmpty(dir) ? fileNameOnly : $"{dir}/{fileNameOnly}";
            AddWithExtSwap(rel);
        }

        return results;
    }

    public static string? ResolveFirstExistingFile(string rootDir, string rawModelFile, string[]? customPriorityDirs = null)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(rawModelFile)) return null;
        var candidates = BuildCandidateRelativePaths(rawModelFile, customPriorityDirs);
        for (int i = 0; i < candidates.Count; i++)
        {
            string full = Path.Combine(rootDir, candidates[i].Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
                return full;
        }
        return null;
    }
}
