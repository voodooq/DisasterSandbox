using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Live;
using Core.Simulation.World;

namespace Core.Simulation.Narrative;

/// <summary>
/// 可选 POV 主角性格原型（6 大预设 + None 群像 + Random 随机）
/// </summary>
public enum ProtagonistArchetype : byte
{
    None = 0,
    Random = 1,
    SelflessMedic = 2,          // 逆行急救员 (#角1 / medic)
    PragmaticEngineer = 3,      // 实用派总工 (#角2 / engineer)
    ShrewdHoarder = 4,          // 精明囤粮客 (#角3 / hoarder)
    ParanoidWhistleblower = 5,  // 多疑吹哨人 (#角4 / whistleblower)
    VeteranElder = 6,           // 退伍老街坊 (#角5 / elder)
    RecklessYouth = 7           // 热血愣头青 (#角6 / youth)
}

public enum TorchSparkState : byte
{
    Inactive = 0,
    Active = 1,
    ExtinguishedPendingRelicCheck = 2,
    CarriedAcrossGeneration = 3,
    ExtinguishedFinal = 4
}

/// <summary>
/// 主角性格原型确定性规格表（严禁修改静态 System Prompt；属性仅用于初始化单名市民并生成其 user JSON voiceStyle）
/// </summary>
public sealed record ProtagonistArchetypeSpec(
    ProtagonistArchetype Archetype,
    string EnvKey,
    int VoteSlot,
    string DisplayName,
    string ShortTag,
    string DefaultOccupation,
    AgentRole DefaultRole,
    NpcGender? PreferredGender,
    int MinAge,
    int MaxAge,
    BodyBuild PreferredBuild,
    float Altruism,
    float Skepticism,
    float Resilience,
    float RiskAversion,
    float Conformity,
    float AuthorityTrust,
    string VoiceStyle)
{
    public static readonly ProtagonistArchetypeSpec[] SixPresets =
    {
        new(
            ProtagonistArchetype.SelflessMedic, "medic", 1,
            "逆行急救员", "急救", "急诊科医生", AgentRole.Doctor, null, 26, 38, BodyBuild.Average,
            Altruism: 0.88f, Skepticism: 0.24f, Resilience: 0.80f, RiskAversion: 0.28f, Conformity: 0.50f, AuthorityTrust: 0.62f,
            "温厚果决，先顾伤员呼吸与撤离次序，短句务实少废话"),
        new(
            ProtagonistArchetype.PragmaticEngineer, "engineer", 2,
            "实用派总工", "总工", "结构工程师", AgentRole.Engineer, null, 34, 48, BodyBuild.Average,
            Altruism: 0.58f, Skepticism: 0.45f, Resilience: 0.78f, RiskAversion: 0.45f, Conformity: 0.35f, AuthorityTrust: 0.52f,
            "理性务实，习惯用数据、距离与备件清单说话，不打鸡血"),
        new(
            ProtagonistArchetype.ShrewdHoarder, "hoarder", 3,
            "精明囤粮客", "囤粮", "商贸个体户", AgentRole.Civilian, null, 32, 46, BodyBuild.Stocky,
            Altruism: 0.16f, Skepticism: 0.58f, Resilience: 0.64f, RiskAversion: 0.78f, Conformity: 0.22f, AuthorityTrust: 0.28f,
            "精打细算、嘴硬现实，开口先算口粮账与自保退路"),
        new(
            ProtagonistArchetype.ParanoidWhistleblower, "whistleblower", 4,
            "多疑吹哨人", "吹哨", "调查记者", AgentRole.Civilian, null, 27, 41, BodyBuild.Slim,
            Altruism: 0.46f, Skepticism: 0.88f, Resilience: 0.70f, RiskAversion: 0.42f, Conformity: 0.15f, AuthorityTrust: 0.14f,
            "犀利质疑、紧盯破绽与矛盾口径，说话带反问与警觉"),
        new(
            ProtagonistArchetype.VeteranElder, "elder", 5,
            "退伍老街坊", "老兵", "退伍工兵", AgentRole.Engineer, NpcGender.Male, 58, 68, BodyBuild.Stocky,
            Altruism: 0.76f, Skepticism: 0.38f, Resilience: 0.90f, RiskAversion: 0.32f, Conformity: 0.48f, AuthorityTrust: 0.58f,
            "沉稳担当、老派街坊口吻，遇事不慌爱用经验压阵"),
        new(
            ProtagonistArchetype.RecklessYouth, "youth", 6,
            "热血愣头青", "热血", "职校学徒", AgentRole.Civilian, null, 15, 17, BodyBuild.Athletic,
            Altruism: 0.66f, Skepticism: 0.32f, Resilience: 0.68f, RiskAversion: 0.14f, Conformity: 0.40f, AuthorityTrust: 0.45f,
            "直率急躁、反应快，像刚跑完步的少年爱冲在前头")
    };

    public static ProtagonistArchetypeSpec? Get(ProtagonistArchetype archetype)
    {
        for (int i = 0; i < SixPresets.Length; i++)
            if (SixPresets[i].Archetype == archetype)
                return SixPresets[i];
        return null;
    }

    public static ProtagonistArchetype FromVoteSlot(int slot) => slot switch
    {
        1 => ProtagonistArchetype.SelflessMedic,
        2 => ProtagonistArchetype.PragmaticEngineer,
        3 => ProtagonistArchetype.ShrewdHoarder,
        4 => ProtagonistArchetype.ParanoidWhistleblower,
        5 => ProtagonistArchetype.VeteranElder,
        6 => ProtagonistArchetype.RecklessYouth,
        _ => ProtagonistArchetype.None
    };

    public static ProtagonistArchetype ParseFromEnv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ProtagonistArchetype.None;
        return raw.Trim().ToLowerInvariant() switch
        {
            "off" or "none" or "0" => ProtagonistArchetype.None,
            "random" or "rand" => ProtagonistArchetype.Random,
            "medic" or "selfless_medic" => ProtagonistArchetype.SelflessMedic,
            "engineer" or "pragmatic_engineer" => ProtagonistArchetype.PragmaticEngineer,
            "hoarder" or "shrewd_hoarder" => ProtagonistArchetype.ShrewdHoarder,
            "whistleblower" or "paranoid_whistleblower" => ProtagonistArchetype.ParanoidWhistleblower,
            "elder" or "veteran_elder" => ProtagonistArchetype.VeteranElder,
            "youth" or "reckless_youth" => ProtagonistArchetype.RecklessYouth,
            _ => ProtagonistArchetype.None
        };
    }

    public static string ToEnvKey(ProtagonistArchetype archetype) => archetype switch
    {
        ProtagonistArchetype.Random => "random",
        _ => Get(archetype)?.EnvKey ?? "off"
    };
}

/// <summary>
/// 局内死亡传火接力记录（100% 源自真实模拟状态与日志）
/// </summary>
public sealed record TorchRelayRecord(
    int FromGeneration,
    int ToGeneration,
    int FromNpcId,
    string FromNpcName,
    ProtagonistArchetype FromArchetype,
    string DeathCauseLabel,
    float DeathX,
    float DeathZ,
    int ToNpcId,
    string ToNpcName,
    float ToX,
    float ToZ,
    float SimHour,
    int InheritedClueCount,
    string RelayReason,
    string EmberMessage);

/// <summary>
/// 跨局断代归档条目
/// </summary>
public sealed record TorchExtinctionEntry(
    DateTimeOffset EndedAt,
    int ReachedGeneration,
    string DisasterSummary,
    string LastBearerName,
    int RelayCountInRun);

/// <summary>
/// 跨局火种血脉持久化模型（TorchLineageBank.json）
/// </summary>
public sealed class TorchLineageBank
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public int NextGeneration { get; set; } = 1;
    public int TotalRelaysAllTime { get; set; }
    public string LastCarriedLesson { get; set; } = string.Empty;
    public string LastCarrierName { get; set; } = string.Empty;
    public DateTimeOffset? LastSavedAt { get; set; }
    public List<TorchExtinctionEntry> ExtinctionHistory { get; set; } = new();

    public string FilePath { get; set; } = string.Empty;

    public static TorchLineageBank LoadOrCreate(string filePath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<TorchLineageBank>(json, JsonOpts);
                if (loaded != null)
                {
                    if (loaded.NextGeneration < 1) loaded.NextGeneration = 1;
                    loaded.ExtinctionHistory ??= new List<TorchExtinctionEntry>();
                    loaded.FilePath = filePath;
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 读取异常时安全回退第 1 代新血脉，不阻断启动
        }

        return new TorchLineageBank { FilePath = filePath, NextGeneration = 1 };
    }

    public bool Save()
    {
        if (string.IsNullOrWhiteSpace(FilePath)) return false;
        try
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            LastSavedAt = DateTimeOffset.UtcNow;
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// 局内 POV 主角初始化、死亡物理就近传火与跨局结算管理器（零 Godot 依赖、零物理作弊）
/// </summary>
public sealed class TorchLineageManager
{
    public const int MaxInheritedCluesPerRelay = 3;
    public const int MaxCluesPerNpc = 16;
    public const int MaxEmberMessageLength = 28;
    public const float WitnessRelayRadiusMeters = 28.0f;

    private readonly List<TorchRelayRecord> _relays = new(16);
    private bool _settled;
    private readonly BroadcastContentGuard _guard = new();

    public bool IsActive => RequestedArchetype != ProtagonistArchetype.None && CurrentBearerNpcId >= 0;
    public ProtagonistArchetype RequestedArchetype { get; private set; } = ProtagonistArchetype.None;
    public ProtagonistArchetype ActiveInitialArchetype { get; private set; } = ProtagonistArchetype.None;
    public int CurrentBearerNpcId { get; private set; } = -1;
    public int InitialGeneration { get; private set; } = 1;
    public int CurrentGeneration { get; private set; } = 1;
    public TorchSparkState SparkState { get; private set; } = TorchSparkState.Inactive;
    public IReadOnlyList<TorchRelayRecord> Relays => _relays;
    public TorchRelayRecord? LatestRelay => _relays.Count > 0 ? _relays[^1] : null;
    public string InitialBearerDisplayName { get; private set; } = string.Empty;
    public ProtagonistArcState Arc { get; } = new();
    public PovBondTracker Bonds { get; } = new();
    public PovBiography? LastRelayBiography { get; private set; }
    public PovBiography? FinalBiography { get; private set; }

    public void InitializeForRun(SimulationEngine engine, ProtagonistArchetype requested, TorchLineageBank? bank = null)
    {
        _relays.Clear();
        _settled = false;
        RequestedArchetype = requested;
        CurrentBearerNpcId = -1;
        ActiveInitialArchetype = ProtagonistArchetype.None;
        SparkState = TorchSparkState.Inactive;
        LastRelayBiography = null;
        FinalBiography = null;
        Bonds.Reset();

        // 先清干净上一轮可能残留在同对象上的标记
        for (int i = 0; i < engine.Agents.Count; i++)
        {
            var a = engine.Agents[i];
            a.IsPovProtagonist = false;
            a.PovArchetype = ProtagonistArchetype.None;
            a.TorchGeneration = 0;
            a.TorchVoiceStyle = string.Empty;
            a.TorchInheritedFromSummary = string.Empty;
            a.TorchEmberMessage = string.Empty;
        }

        if (requested == ProtagonistArchetype.None || engine.Agents.Count == 0)
            return;

        ProtagonistArchetype resolved = requested == ProtagonistArchetype.Random
            ? ProtagonistArchetypeSpec.SixPresets[Math.Abs(engine.Config.Seed) % ProtagonistArchetypeSpec.SixPresets.Length].Archetype
            : requested;
        var spec = ProtagonistArchetypeSpec.Get(resolved);
        if (spec == null)
            return;

        // 优先挑选一名非内奸、未被驱逐且尚存活的市民，避免开局主角就是内奸导致观演错位
        NPCAgent? chosen = engine.Agents.FirstOrDefault(a => a.IsAlive && !a.IsSaboteur && !a.IsExposedOrExpelled)
                           ?? engine.Agents.FirstOrDefault(a => a.IsAlive);
        if (chosen == null)
            return;

        int startGen = bank != null ? Math.Max(1, bank.NextGeneration) : 1;
        InitialGeneration = startGen;
        CurrentGeneration = startGen;
        ActiveInitialArchetype = resolved;
        CurrentBearerNpcId = chosen.Id;
        SparkState = TorchSparkState.Active;

        // 按原型规格确定性定制该主角（零无敌、零瞬移、零赠送装备，仅定制性格/职业/年龄段/口吻）
        var rng = new Random(engine.Config.Seed ^ 0x5A3C);
        chosen.Occupation = spec.DefaultOccupation;
        chosen.Role = spec.DefaultRole;
        chosen.Age = rng.Next(spec.MinAge, spec.MaxAge + 1);
        chosen.Build = spec.PreferredBuild;
        if (spec.PreferredGender.HasValue)
            chosen.Gender = spec.PreferredGender.Value;

        chosen.Traits.Altruism = spec.Altruism;
        chosen.Traits.Skepticism = spec.Skepticism;
        chosen.Traits.Resilience = spec.Resilience;
        chosen.Traits.RiskAversion = spec.RiskAversion;
        chosen.Traits.Conformity = spec.Conformity;
        chosen.Traits.AuthorityTrust = spec.AuthorityTrust;

        chosen.IsPovProtagonist = true;
        chosen.PovArchetype = resolved;
        chosen.TorchGeneration = startGen;
        chosen.TorchVoiceStyle = spec.VoiceStyle;
        InitialBearerDisplayName = $"{chosen.Name}({spec.ShortTag})";

        if (bank != null && startGen > 1 && !string.IsNullOrWhiteSpace(bank.LastCarriedLesson))
        {
            string safeLesson = SanitizeShortEmber(bank.LastCarriedLesson);
            chosen.TorchInheritedFromSummary = !string.IsNullOrWhiteSpace(bank.LastCarrierName)
                ? $"上代火种·{bank.LastCarrierName}"
                : $"第{startGen - 1}代火种";
            chosen.TorchEmberMessage = safeLesson;
            chosen.PushMemory(engine.ElapsedSimHours, $"[跨局火种·第{startGen}代] 承接上代经验：{safeLesson}", 0.90f);
        }

        Arc.InitializeFromAgent(chosen, resolved, inheritedFromPrev: bank != null && startGen > 1, simHour: engine.ElapsedSimHours);
    }

    /// <summary>
    /// 死亡传火检测：仅当前现役主角阵亡时按 3 级物理就近优先级移交真实线索与遗言，绝不伪造内容
    /// </summary>
    public bool TryHandleAgentDeath(SimulationEngine engine, NPCAgent deceased, out TorchRelayRecord? relayRecord)
    {
        relayRecord = null;
        if (SparkState != TorchSparkState.Active || deceased.Id != CurrentBearerNpcId)
            return false;

        string deathCause = deceased.CauseOfDeath == DeathCause.DynamicAnomaly && !string.IsNullOrWhiteSpace(deceased.CustomDeathCauseLabel)
            ? deceased.CustomDeathCauseLabel
            : SurvivalReport.GetDeathCauseLabel(deceased.CauseOfDeath);

        string emberMsg = ExtractRealEmberMessage(deceased, deathCause);
        List<string> validClues = ExtractValidClues(deceased, MaxInheritedCluesPerRelay);
        int fromGen = deceased.TorchGeneration > 0 ? deceased.TorchGeneration : CurrentGeneration;
        var fromArch = deceased.PovArchetype;
        deceased.IsPovProtagonist = false;

        Arc.RecordEvent(ArcEventKind.FinalSettlement, engine.ElapsedSimHours, $"因{deathCause}倒下", out _);
        var (heir, relayReason) = PickPhysicalHeir(engine, deceased);
        LastRelayBiography = PovBiographyBuilder.Build(deceased, Arc, fromGen, survived: false, relayed: heir != null, deathCause, Bonds.GetTopBonds(3));
        if (heir == null)
        {
            FinalBiography = LastRelayBiography;
            CurrentBearerNpcId = -1;
            SparkState = TorchSparkState.ExtinguishedPendingRelicCheck;
            return false;
        }

        int inheritedCount = 0;
        for (int i = 0; i < validClues.Count && heir.KnownClues.Count < MaxCluesPerNpc; i++)
        {
            string clue = validClues[i];
            if (!heir.KnownClues.Contains(clue, StringComparer.Ordinal))
            {
                heir.KnownClues.Add(clue);
                inheritedCount++;
            }
        }

        int nextGen = fromGen + 1;
        CurrentGeneration = nextGen;
        CurrentBearerNpcId = heir.Id;
        heir.IsPovProtagonist = true;
        if (heir.PovArchetype == ProtagonistArchetype.None)
            heir.PovArchetype = ActiveInitialArchetype;
        heir.TorchGeneration = nextGen;
        heir.TorchInheritedFromSummary = $"{deceased.Name}（{deathCause}）";
        heir.TorchEmberMessage = emberMsg;
        heir.PushMemory(
            engine.ElapsedSimHours,
            $"[火种相传·第{nextGen}代] 接过{deceased.Name}（{deathCause}）火种：{emberMsg}" + (inheritedCount > 0 ? $"（含{inheritedCount}条遗留线索）" : string.Empty),
            0.96f);

        relayRecord = new TorchRelayRecord(
            fromGen,
            nextGen,
            deceased.Id,
            deceased.Name,
            fromArch,
            deathCause,
            deceased.X,
            deceased.Z,
            heir.Id,
            heir.Name,
            heir.X,
            heir.Z,
            engine.ElapsedSimHours,
            inheritedCount,
            relayReason,
            emberMsg);
        _relays.Add(relayRecord);

        // 继承者开启新一轮成长弧光，并把前任记为「恩人/引路人」羁绊
        Bonds.Reset();
        Arc.InitializeFromAgent(heir, heir.PovArchetype, inheritedFromPrev: true, simHour: engine.ElapsedSimHours);
        int inheritEvtId = Arc.Beats.Count > 0 ? Arc.Beats[0].EventId : 1;
        Bonds.RecordInteraction(PovBondKind.Benefactor, deceased.Id, deceased.Name, weight: 2, sourceEventId: inheritEvtId);
        return true;
    }

    /// <summary>
    /// 终局火种血脉结算：有传火者幸存或有物理遗物载体扛过灾难则递增保存，否则归档断代并重置第 1 代
    /// </summary>
    public void SettleCompletedRun(SimulationEngine engine, TorchLineageBank bank, bool hasSurvivingRelic)
    {
        if (_settled || RequestedArchetype == ProtagonistArchetype.None)
            return;
        _settled = true;

        bool bearerSurvived = CurrentBearerNpcId >= 0
                              && CurrentBearerNpcId < engine.Agents.Count
                              && engine.Agents[CurrentBearerNpcId].IsAlive;
        bank.TotalRelaysAllTime += _relays.Count;

        if (CurrentBearerNpcId >= 0 && CurrentBearerNpcId < engine.Agents.Count)
        {
            var finalHolder = engine.Agents[CurrentBearerNpcId];
            string finalCause = finalHolder.CauseOfDeath == DeathCause.DynamicAnomaly && !string.IsNullOrWhiteSpace(finalHolder.CustomDeathCauseLabel)
                ? finalHolder.CustomDeathCauseLabel
                : SurvivalReport.GetDeathCauseLabel(finalHolder.CauseOfDeath);
            Arc.RecordEvent(ArcEventKind.FinalSettlement, engine.ElapsedSimHours, bearerSurvived ? "坚守至终局" : $"因{finalCause}落幕", out _);
            FinalBiography = PovBiographyBuilder.Build(finalHolder, Arc, CurrentGeneration, bearerSurvived, relayed: false, finalCause, Bonds.GetTopBonds(3));
        }

        if (bearerSurvived || hasSurvivingRelic)
        {
            SparkState = TorchSparkState.CarriedAcrossGeneration;
            bank.NextGeneration = CurrentGeneration + 1;
            var carrier = (CurrentBearerNpcId >= 0 && CurrentBearerNpcId < engine.Agents.Count)
                ? engine.Agents[CurrentBearerNpcId]
                : null;
            bank.LastCarrierName = carrier?.Name ?? (_relays.Count > 0 ? _relays[^1].ToNpcName : string.Empty);
            string rawLesson = carrier != null
                ? ExtractRealEmberMessage(carrier, engine.GetDisasterSummary())
                : (_relays.Count > 0 ? _relays[^1].EmberMessage : $"曾在《{engine.GetDisasterSummary()}》留下火种载体");
            bank.LastCarriedLesson = SanitizeShortEmber(rawLesson);
        }
        else
        {
            SparkState = TorchSparkState.ExtinguishedFinal;
            string lastName = _relays.Count > 0 ? _relays[^1].ToNpcName : InitialBearerDisplayName;
            bank.ExtinctionHistory.Add(new TorchExtinctionEntry(
                DateTimeOffset.UtcNow,
                CurrentGeneration,
                engine.GetDisasterSummary(),
                lastName,
                _relays.Count));
            if (bank.ExtinctionHistory.Count > 40)
                bank.ExtinctionHistory.RemoveAt(0);
            bank.NextGeneration = 1;
            bank.LastCarriedLesson = string.Empty;
            bank.LastCarrierName = string.Empty;
        }

        bank.Save();
    }

    public bool DidBearerSurvive(SimulationEngine engine)
        => CurrentBearerNpcId >= 0 && CurrentBearerNpcId < engine.Agents.Count && engine.Agents[CurrentBearerNpcId].IsAlive;

    public string BuildCompactChainSummary(IReadOnlyList<NPCAgent> agents)
    {
        if (RequestedArchetype == ProtagonistArchetype.None || string.IsNullOrWhiteSpace(InitialBearerDisplayName))
            return string.Empty;

        var parts = new List<string>(_relays.Count + 2) { InitialBearerDisplayName };
        for (int i = 0; i < _relays.Count; i++)
        {
            var r = _relays[i];
            parts.Add(r.ToNpcName);
        }
        bool survived = CurrentBearerNpcId >= 0 && CurrentBearerNpcId < agents.Count && agents[CurrentBearerNpcId].IsAlive;
        string tail = survived ? "(幸存)" : "(熄灭)";
        return $"{string.Join(" → ", parts)}{tail} · 薪火第{CurrentGeneration}代";
    }

    /// <summary>
    /// 3 级物理就近继承人挑选：1) 28m 目击同伴 -> 2) 同阵营/互助幸存者 -> 3) 最近清醒市民（优先非内奸，绝不传给已死/被驱逐者）
    /// </summary>
    private static (NPCAgent? Heir, string Reason) PickPhysicalHeir(SimulationEngine engine, NPCAgent deceased)
    {
        var eligible = engine.Agents
            .Where(a => a.Id != deceased.Id && a.IsAlive && !a.HasEscapedRegion && !a.IsExposedOrExpelled)
            .ToList();
        if (eligible.Count == 0)
            return (null, "全城无存活继承者");

        static float DistSq(NPCAgent a, NPCAgent b)
        {
            float dx = a.X - b.X;
            float dz = a.Z - b.Z;
            return dx * dx + dz * dz;
        }

        // 优先在非内奸池中选择；仅当全城存活者全是内奸时才退回全部合规池
        var nonSabPool = eligible.Where(a => !a.IsSaboteur).ToList();
        var pool = nonSabPool.Count > 0 ? nonSabPool : eligible;

        // 1) <= 28m 现场目击同伴（同目标或距前任最近）
        float r2 = WitnessRelayRadiusMeters * WitnessRelayRadiusMeters;
        var witness = pool
            .Where(a => DistSq(a, deceased) <= r2)
            .OrderByDescending(a => a.ActiveTaskKind != NpcTaskKind.None && a.ActiveTaskKind == deceased.ActiveTaskKind)
            .ThenBy(a => DistSq(a, deceased))
            .ThenBy(a => a.Id)
            .FirstOrDefault();
        if (witness != null)
            return (witness, "28m现场目击继承");

        // 2) 同阵营（同 KOL 阵营或彼此上下级）或曾有记忆提及互助者
        var ally = pool
            .Where(a =>
                (deceased.FollowingKolId.HasValue && a.FollowingKolId == deceased.FollowingKolId)
                || (deceased.IsKol && a.FollowingKolId == deceased.Id)
                || (a.IsKol && deceased.FollowingKolId == a.Id)
                || a.Memories.Any(m => m.Summary.Contains(deceased.Name, StringComparison.Ordinal)))
            .OrderBy(a => DistSq(a, deceased))
            .ThenBy(a => a.Id)
            .FirstOrDefault();
        if (ally != null)
            return (ally, "同阵营/旧识继承");

        // 3) 最近且清醒的存活市民
        var nearest = pool
            .OrderBy(a => a.IsShockFrozen ? 1 : 0)
            .ThenBy(a => DistSq(a, deceased))
            .ThenBy(a => a.Id)
            .FirstOrDefault();
        return (nearest, "最近清醒市民继承");
    }

    private static List<string> ExtractValidClues(NPCAgent deceased, int maxCount)
    {
        var result = new List<string>(maxCount);
        for (int i = deceased.KnownClues.Count - 1; i >= 0 && result.Count < maxCount; i--)
        {
            string c = (deceased.KnownClues[i] ?? string.Empty).Trim();
            if (c.Length == 0) continue;
            if (c.Contains("[已证伪]", StringComparison.Ordinal)
                || c.Contains("假线索", StringComparison.Ordinal)
                || c.Contains("伪造", StringComparison.Ordinal))
                continue;
            if (!result.Contains(c, StringComparer.Ordinal))
                result.Add(c);
        }
        return result;
    }

    private string ExtractRealEmberMessage(NPCAgent deceased, string fallbackCause)
    {
        // 100% 源自前任真实记忆/最后发言/最后目标，绝不伪造剧本
        string raw = string.Empty;
        if (deceased.ActiveDirective != null && !string.IsNullOrWhiteSpace(deceased.ActiveDirective.SpeechBubble))
            raw = deceased.ActiveDirective.SpeechBubble;
        else if (deceased.Memories.Count > 0)
            raw = deceased.Memories[^1].Summary;
        else if (!string.IsNullOrWhiteSpace(deceased.ActiveDirective?.InnerMonologue))
            raw = deceased.ActiveDirective.InnerMonologue;
        else
            raw = $"留意{fallbackCause}，活下去把线索查到底";

        return SanitizeShortEmber(raw);
    }

    private string SanitizeShortEmber(string raw)
    {
        string cleaned = _guard.SanitizeBroadcastText(raw)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (cleaned.Length == 0)
            cleaned = "守住火种，别轻易放弃";
        return cleaned.Length > MaxEmberMessageLength
            ? cleaned[..MaxEmberMessageLength]
            : cleaned;
    }
}
