using Core.Simulation.Crises;
using Core.Simulation.World;

namespace Core.Simulation.Agents;

public enum AgentRole
{
    Civilian,
    Doctor,
    Police,
    Engineer,
    CommunityLeader
}

public enum NpcGender : byte
{
    Male = 0,
    Female = 1
}

public enum AgeGroup : byte
{
    Youth = 0,      // 12~17岁 少年
    YoungAdult = 1, // 18~34岁 青年
    MiddleAged = 2, // 35~54岁 中年
    Senior = 3      // 55~76岁 长者
}

public enum BodyBuild : byte
{
    Slim = 0,       // 纤瘦
    Average = 1,    // 匀称
    Athletic = 2,   // 健壮
    Stocky = 3      // 敦实
}

public enum ActionType
{
    LiveNormally,
    HoardSupplies,
    Evacuate,
    FortifyShelter,
    HelpOthers,
    LootSupplies,
    FleeDanger,
    Dead
}

public enum HealthInfectionState
{
    Susceptible,
    Exposed,
    Infected,
    Recovered
}

public enum DeathCause
{
    None,
    Fire,
    Plague,
    ChaosTrample,
    DelayedRescue,
    ZombieBite,
    AlienStrike,
    WarBombing,
    Starvation,
    DynamicAnomaly,
    UntreatedBleeding
}

/// <summary>
/// 意见领袖（KOL）核心思想派系，直接决定其向追随者灌输的信念方向与行为执行指令
/// </summary>
public enum KolIdeology : byte
{
    None = 0,
    OrderlyEvacuation = 1, // 秩序撤离派：号召全员有序撤往北山安全区
    FortifyAndHoard = 2,   // 囤货固守派：反感挤高速，带队抢囤物资后回家固守
    Denialist = 3,         // 否认辟谣派：宣称是恐慌骗局，号召照常生活逛街
    AnarchistLooter = 4    // 末日掠夺派：趁乱煽动暴徒横扫商业区抢夺资源
}

public struct AgentTraits
{
    public float RiskAversion;
    public float Conformity;
    public float Altruism;
    public float AuthorityTrust;
    public float Skepticism;
    public float Resilience;
}

public sealed class MemoryEntry
{
    public float SimHour { get; init; }
    public string Summary { get; init; } = string.Empty;
    public float Importance { get; init; }
}

/// <summary>
/// 开放式 AI 自由发明武器与抗灾工具：不限制具体道具类型，由 AI 自由命名与编写制造原理，
/// 并映射到 5 维通用物理效应权重（灭火、医疗防护、反击僵尸、防爆护盾、载具加油/机动）在世界中真实生效。
/// </summary>
public sealed class CraftedTool
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string CreatorName { get; init; } = string.Empty;
    public string CreatorOccupation { get; init; } = string.Empty;

    public float FireSuppression { get; init; }   // [0,1] 扑灭周边火势与浓烟
    public float MedicalProtection { get; init; } // [0,1] 抗疫防毒与救治附近伤员
    public float CombatPower { get; init; }       // [0,1] 击退与反杀近身僵尸
    public float BlastShielding { get; init; }    // [0,1] 战争轰炸与外星光束护盾减伤
    public float MobilityUtility { get; init; }   // [0,1] 现场给抛锚车辆加油/开路增效

    public float Durability { get; set; } = 1.0f;
    public int UsesCount { get; set; }
    /// <summary>
    /// 有效防护秒数累计器（每累计满 1 秒真实抗灾工作计 1 次 UsesCount，避免 20Hz 物理步刷出失真的“效800次”）
    /// </summary>
    public float UseAccumSec { get; set; }

    public string GetPrimaryEffectTag()
    {
        float max = MathF.Max(FireSuppression, MathF.Max(MedicalProtection, MathF.Max(CombatPower, MathF.Max(BlastShielding, MobilityUtility))));
        if (max <= 0.05f) return "通用求生";
        if (CombatPower >= max) return "⚔️武装防卫";
        if (FireSuppression >= max) return "🧯灭火阻燃";
        if (MedicalProtection >= max) return "💉医疗防毒";
        if (BlastShielding >= max) return "🛡️防爆掩护";
        return "⛽加油开路";
    }

    public CraftedTool CloneForFollower() => new()
    {
        Name = Name,
        Description = Description,
        CreatorName = CreatorName,
        CreatorOccupation = CreatorOccupation,
        FireSuppression = FireSuppression * 0.90f,
        MedicalProtection = MedicalProtection * 0.90f,
        CombatPower = CombatPower * 0.90f,
        BlastShielding = BlastShielding * 0.90f,
        MobilityUtility = MobilityUtility * 0.90f,
        Durability = 0.85f
    };
}

/// <summary>
/// AI 为 KOL 自主拟定的外交/权谋指令（结盟、劫粮、抹黑、祸水东引、背刺）
/// </summary>
public readonly record struct AIDiplomacyOrder(
    string Action,
    int TargetKolId,
    string Reason);

/// <summary>
/// AI 自主发起的互助施救或危难求助指令（先保自己活下去，余力之下决定是否救人）
/// </summary>
public readonly record struct NpcAidOrder(
    string ActionType, // heal / share_food / rescue / calm / share_tool / beg_help
    int? TargetNpcId,
    string Note);

public sealed class LLMDirective
{
    public float ActiveUntilHour { get; init; }
    public string GoalTag { get; init; } = string.Empty;
    public string SpeechBubble { get; init; } = string.Empty;
    public string InnerMonologue { get; init; } = string.Empty;
    public float BroadcastConfidence { get; init; }
    public Dictionary<ActionType, float> ActionBiases { get; init; } = new();

    // 开放式 AI 自主演化扩展字段：自由创派主张、自由发明工具、自主外交权谋、@回复互动、图片表情、视觉观察与纯AI直接决策
    public string? ProposedPersona { get; init; }
    public ActionType? ChosenAction { get; init; }
    public string TargetIntent { get; init; } = string.Empty;
    public bool WantBecomeKol { get; init; }
    /// <summary>
    /// AI 自主决定站队：null 表示保持不变，-1 表示脱离阵营独立，>=0 表示自主追随指定 KOL ID
    /// </summary>
    public int? WantFollowKolId { get; init; }
    public string? ProposedDoctrineName { get; init; }
    public string? ProposedManifesto { get; init; }
    public CraftedTool? InventedTool { get; init; }
    public AIDiplomacyOrder? DiplomacyOrder { get; init; }
    public int? ReplyToNpcId { get; init; }
    public string StickerId { get; init; } = string.Empty;
    public string VisualObservation { get; init; } = string.Empty;
    /// <summary>
    /// AI 完全自主分析决策的行走路线与目的地规划
    /// </summary>
    public AutonomousMovePlan? MovePlan { get; init; }
    /// <summary>
    /// AI 自主发起的灾前危机化解尝试（研发、调研、协作、外交和谈等）
    /// </summary>
    public CrisisAttemptOrder? CrisisAction { get; init; }
    /// <summary>
    /// AI 决定在公开频道向全城分享的线索碎片
    /// </summary>
    public string SharedClue { get; init; } = string.Empty;
    /// <summary>
    /// AI 看完资料馆目录索引后自主决定借阅学习的短卷号（如 "C1"、"C2"）
    /// </summary>
    public string RequestedStudyCaseCode { get; init; } = string.Empty;
    /// <summary>
    /// AI 一次性读完某卷资料后用自身职业视角提炼的个人学习心得（<=34字，消化后立即卸下原卷正文）
    /// </summary>
    public string StudyInsight { get; init; } = string.Empty;
    /// <summary>
    /// AI 主动选择把个人学习心得传授给哪位同伴的 NPC ID
    /// </summary>
    public int? TeachTargetNpcId { get; init; }
    /// <summary>
    /// AI 在交互中主动推举/响应支持的领头人 NPC ID（达成共识才诞生 KOL，绝不强塞）
    /// </summary>
    public int? EndorseLeaderNpcId { get; init; }
    /// <summary>
    /// 现役 KOL 主动选择卸任解散团队、回归单打独斗
    /// </summary>
    public bool WantStepDownKol { get; init; }
    /// <summary>
    /// AI 自主决定的互助施救或陷入危难时的求助动作
    /// </summary>
    public NpcAidOrder? AidOrder { get; init; }
    /// <summary>
    /// AI 自主发起的自建防空洞/庇护所建造、入住、加固或公共存粮动作
    /// </summary>
    public ShelterActionOrder? ShelterOrder { get; init; }
    /// <summary>
    /// 绝境 NPC 自主选择的物理留痕/文明火种封存指令（会暂停移动逃生并消耗体力与时间）
    /// </summary>
    public Analytics.LegacyActionOrder? LegacyOrder { get; init; }
    /// <summary>
    /// 第二期「暗流」隐藏破坏者自主发起的物理破坏指令（引擎硬校验仅真实内奸可执行，普通市民幻觉填出静默忽略）
    /// </summary>
    public SabotageActionOrder? SabotageOrder { get; init; }
    /// <summary>
    /// 市民基于现场目击与推理发起的公开质询目标 NPC ID
    /// </summary>
    public int? AccuseTargetNpcId { get; init; }
    /// <summary>
    /// 公开质询理由（<=24字）
    /// </summary>
    public string AccuseReason { get; init; } = string.Empty;
}

public sealed class NPCAgent
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public AgentRole Role { get; set; }
    /// <summary>
    /// 细粒度中文社会职业身份（如“急诊科医生”“外卖骑手”“自媒体博主”“超市老板”）
    /// </summary>
    public string Occupation { get; set; } = "市民";

    // 人口学属性：性别、真实年龄与体型（直接决定 3D 造型比例、对外界认知风格、移速、口粮代谢及抗灾/抗伤能力）
    public NpcGender Gender { get; set; } = NpcGender.Male;
    public int Age { get; set; } = 30;
    public BodyBuild Build { get; set; } = BodyBuild.Average;

    public AgeGroup AgeGroup => Age < 18
        ? AgeGroup.Youth
        : Age < 35
            ? AgeGroup.YoungAdult
            : Age < 55
                ? AgeGroup.MiddleAged
                : AgeGroup.Senior;

    /// <summary>
    /// 步行/奔跑速度倍率（青壮健壮移速更快，高龄长者与敦实体型相对偏慢）
    /// </summary>
    public float MoveSpeedMultiplier
    {
        get
        {
            float ageFactor = AgeGroup switch
            {
                AgeGroup.Youth      => 0.94f,
                AgeGroup.YoungAdult => 1.07f,
                AgeGroup.MiddleAged => 0.97f,
                _                   => 0.78f
            };
            float genderFactor = Gender == NpcGender.Male ? 1.03f : 0.97f;
            float buildFactor = Build switch
            {
                BodyBuild.Athletic => 1.06f,
                BodyBuild.Slim     => 1.02f,
                BodyBuild.Stocky   => 0.92f,
                _                  => 1.00f
            };
            return Math.Clamp(ageFactor * genderFactor * buildFactor, 0.68f, 1.18f);
        }
    }

    /// <summary>
    /// 物理/环境灾害综合抗伤系数（>1 抗性强更减伤，<1 较脆弱更易受重伤）
    /// </summary>
    public float PhysicalResistance
    {
        get
        {
            float ageFactor = AgeGroup switch
            {
                AgeGroup.Youth      => 0.82f,
                AgeGroup.YoungAdult => 1.08f,
                AgeGroup.MiddleAged => 1.00f,
                _                   => 0.76f
            };
            float genderFactor = Gender == NpcGender.Male ? 1.04f : 0.96f;
            float buildFactor = Build switch
            {
                BodyBuild.Athletic => 1.15f,
                BodyBuild.Stocky   => 1.09f,
                BodyBuild.Slim     => 0.88f,
                _                  => 1.00f
            };
            return Math.Clamp(ageFactor * genderFactor * buildFactor, 0.65f, 1.35f);
        }
    }

    /// <summary>
    /// 传染病与生物异变易感倍率（长者与少年更易感染，健壮青年免疫力更强）
    /// </summary>
    public float InfectionSusceptibility
    {
        get
        {
            float ageFactor = AgeGroup switch
            {
                AgeGroup.Senior     => 1.30f,
                AgeGroup.Youth      => 1.14f,
                AgeGroup.YoungAdult => 0.86f,
                _                   => 1.00f
            };
            float buildFactor = Build switch
            {
                BodyBuild.Athletic => 0.86f,
                BodyBuild.Slim     => 1.08f,
                BodyBuild.Stocky   => 1.03f,
                _                  => 1.00f
            };
            return Math.Clamp(ageFactor * buildFactor, 0.72f, 1.45f);
        }
    }

    /// <summary>
    /// 每日基础口粮代谢倍率（健壮/敦实与男性体能强但耗粮稍多，长者/女性/纤瘦更耐省粮）
    /// </summary>
    public float FoodConsumptionMultiplier
    {
        get
        {
            float ageFactor = AgeGroup switch
            {
                AgeGroup.Senior     => 0.86f,
                AgeGroup.Youth      => 0.95f,
                AgeGroup.YoungAdult => 1.05f,
                _                   => 1.00f
            };
            float genderFactor = Gender == NpcGender.Male ? 1.05f : 0.94f;
            float buildFactor = Build switch
            {
                BodyBuild.Athletic => 1.08f,
                BodyBuild.Stocky   => 1.10f,
                BodyBuild.Slim     => 0.90f,
                _                  => 1.00f
            };
            return Math.Clamp(ageFactor * genderFactor * buildFactor, 0.75f, 1.22f);
        }
    }

    /// <summary>
    /// 力量与徒手对抗系数（影响废墟自脱、挣脱丧尸扑咬及抢粮冲突体格博弈）
    /// </summary>
    public float PhysicalStrength
    {
        get
        {
            float ageFactor = AgeGroup switch
            {
                AgeGroup.YoungAdult => 1.10f,
                AgeGroup.MiddleAged => 1.02f,
                AgeGroup.Youth      => 0.76f,
                _                   => 0.72f
            };
            float genderFactor = Gender == NpcGender.Male ? 1.08f : 0.92f;
            float buildFactor = Build switch
            {
                BodyBuild.Athletic => 1.18f,
                BodyBuild.Stocky   => 1.12f,
                BodyBuild.Slim     => 0.84f,
                _                  => 1.00f
            };
            return Math.Clamp(ageFactor * genderFactor * buildFactor, 0.58f, 1.40f);
        }
    }

    /// <summary>
    /// 按自身生理抗灾系数折算实际承受伤害（抗性强显著减伤，老幼纤瘦承受更高创伤）
    /// </summary>
    public float ScaleIncomingDamage(float rawDamage) =>
        rawDamage <= 0f ? 0f : rawDamage / MathF.Max(0.55f, PhysicalResistance);

    public string GetGenderLabel() => Gender == NpcGender.Female ? "女" : "男";

    public string GetAgeGroupLabel() => AgeGroup switch
    {
        AgeGroup.Youth      => "少年",
        AgeGroup.YoungAdult => "青年",
        AgeGroup.MiddleAged => "中年",
        _                   => "长者"
    };

    public string GetBuildLabel() => Build switch
    {
        BodyBuild.Slim     => "纤瘦",
        BodyBuild.Athletic => "健壮",
        BodyBuild.Stocky   => "敦实",
        _                  => "匀称"
    };

    public string GetDemographicShortTag() => $"{GetGenderLabel()}·{Age}岁·{GetBuildLabel()}";

    public string GetDemographicBriefForAi()
    {
        string spd = MoveSpeedMultiplier >= 1.06f ? "快步" : (MoveSpeedMultiplier <= 0.86f ? "慢步" : "常速");
        string res = PhysicalResistance >= 1.12f ? "抗灾强" : (PhysicalResistance <= 0.86f ? "体弱抗性低" : "抗性中");
        string extra = FoodConsumptionMultiplier <= 0.90f
            ? "/省粮"
            : (PhysicalStrength >= 1.15f ? "/力大" : string.Empty);
        return $"{GetGenderLabel()}·{Age}岁({GetAgeGroupLabel()})·{GetBuildLabel()}·{spd}/{res}{extra}";
    }
    /// <summary>
    /// 由大模型为该 NPC 独立生成的专属灵魂人格档案（性格、执念、价值观与处事风格，贯穿全剧）
    /// </summary>
    public string PersonaBio { get; set; } = string.Empty;
    /// <summary>
    /// 累计由真实 AI 大脑亲自做出的独立决策次数（纯 AI 模式下用于直观追踪每个灵魂的思考活跃度）
    /// </summary>
    public int AiDecisionCount { get; set; }
    /// <summary>
    /// 上次完成独立 AI 思考时持有的保密线索数（用于在灾前新攒够 ≥2 条线索时触发“获取情报即思考”高优唤醒）
    /// </summary>
    public int LastThoughtClueCount { get; set; }
    /// <summary>
    /// 上次通过“获取情报即思考”通道插队唤醒的调度器时钟（秒），用于冷却防单人垄断算力
    /// </summary>
    public double LastClueWakeupClockSec { get; set; } = -999.0;
    /// <summary>
    /// AI 亲定的目的地意图（north_camp / supermarket / hospital / home / follow_kol / stay / roam）
    /// </summary>
    public string AiTargetIntent { get; set; } = string.Empty;

    public float X { get; set; }
    public float Z { get; set; }
    public float VelX { get; set; }
    public float VelZ { get; set; }
    public float HeadingX { get; set; }
    public float HeadingZ { get; set; } = -1f;
    public int WalkEdgeId { get; set; } = -1;
    public int WalkPrevNodeId { get; set; } = -1;
    public float WalkProgress { get; set; }
    public float WalkLateralOffset { get; set; }
    /// <summary>
    /// 上次从车辆下车的模拟时刻（用于冷却，避免抵达目的地刚下车操作又立刻被路过车辆重新吸上车）
    /// </summary>
    public float LastVehicleDisembarkSimHour { get; set; } = -99f;
    /// <summary>
    /// 上次下车时的车辆 ID 与当时正在前往的目标坐标（用于严禁下车步行后又为同一目标钻回原车打转）
    /// </summary>
    public int LastDisembarkVehicleId { get; set; } = -1;
    public bool HasLastDisembarkGoal { get; set; }
    public float LastDisembarkGoalX { get; set; }
    public float LastDisembarkGoalZ { get; set; }
    /// <summary>
    /// 上次在超市领取有限库存口粮的模拟时刻（防同帧刷空货架）
    /// </summary>
    public float LastSupermarketRestockSimHour { get; set; } = -99f;
    public float HomeX { get; init; }
    public float HomeZ { get; init; }
    public float TargetX { get; set; }
    public float TargetZ { get; set; }

    public AgentTraits Traits;

    public float Health { get; set; } = 1.0f;
    public float Panic { get; set; } = 0.05f;
    public float SuppliesDays { get; set; } = 3.0f;
    public ActionType CurrentAction { get; set; } = ActionType.LiveNormally;
    public float ActionLockTimer { get; set; }
    public bool IsAlive => Health > 0f && !IsZombie;
    /// <summary>
    /// 是否具备合法且物理可行的驾驶资格：必须是成年人（Age >= 18，未成年人严禁开车），且清醒未流血/未被困/未僵直
    /// </summary>
    public bool CanDriveVehicle => IsAlive && Age >= 18 && !IsTrapped && !IsShockFrozen && !IsBleeding;
    public DeathCause CauseOfDeath { get; set; } = DeathCause.None;
    /// <summary>
    /// 当 CauseOfDeath == DynamicAnomaly 时记录本局动态原创灾难的精准死因（如“极寒暴风雪冻毙”“近地陨石冲击”）
    /// </summary>
    public string CustomDeathCauseLabel { get; set; } = string.Empty;
    public bool InSafeZone { get; set; }

    // 灵活多元求生状态：自建防空洞/庇护所入住 + 四向突围逃离受灾城市
    public int? ShelteredInId { get; set; }
    public int SheltersBuiltCount { get; set; }
    public float ActiveShelterFireMitigation { get; set; }
    public float ActiveShelterBlastMitigation { get; set; }
    public float ActiveShelterBioMitigation { get; set; }
    public float ActiveShelterThermalMitigation { get; set; }
    public float ActiveShelterZombieMitigation { get; set; }

    /// <summary>
    /// 是否已携带足够口粮/载具从地图四向任意未封堵安全出口成功逃离受灾城市边界
    /// </summary>
    public bool HasEscapedRegion { get; set; }
    public string EscapedDirectionLabel { get; set; } = string.Empty;
    /// <summary>
    /// 是否已登上城郊停机坪应急直升机等待起飞（登机后从地面步行渲染隐藏，若飞机起飞前遭极端打击报废则负伤迫降下机）
    /// </summary>
    public bool IsBoardedEvacAircraft { get; set; }

    // 认知信念
    public float DisasterConfidence { get; set; } = 0.08f;
    public float PerceivedSeverity { get; set; } = 0.75f;
    public float EstimatedHoursLeft { get; set; } = 24f;

    // 瘟疫 SEIR 状态
    public HealthInfectionState InfectionState { get; set; } = HealthInfectionState.Susceptible;
    public float InfectionTimerHours { get; set; }

    // 突发意外困境与互助施救状态（流血持续掉血 / 废墟受困 / 急性惊恐僵直 / 施救与受助记录）
    public bool IsBleeding { get; set; }
    public float BleedingSeverity { get; set; } // [0.2, 1.0] 决定持续流血速率
    public bool IsTrapped { get; set; }
    public float TrappedTimerSec { get; set; }
    public bool IsShockFrozen { get; set; }
    public float ShockFrozenTimerSec { get; set; }
    public int TimesHelpedOthers { get; set; }
    public int TimesRescued { get; set; }
    public int? LastSavedByNpcId { get; set; }
    public float LastDistressCallSimHour { get; set; } = -99f;

    public bool HasAnyDistress =>
        IsAlive && (IsBleeding || IsTrapped || IsShockFrozen || InfectionState == HealthInfectionState.Infected || SuppliesDays < 0.85f || Health < 0.45f);

    public string GetCompactDistressTag()
    {
        var tags = new List<string>(3);
        if (IsTrapped) tags.Add("被困求救");
        if (IsBleeding) tags.Add("流血掉血");
        if (InfectionState == HealthInfectionState.Infected) tags.Add("感染急需药");
        if (SuppliesDays < 0.85f) tags.Add("极度缺粮");
        if (IsShockFrozen) tags.Add("惊恐僵直");
        if (tags.Count == 0 && Health < 0.45f) tags.Add("重伤垂危");
        return string.Join("/", tags.Take(2));
    }

    // 僵尸转化状态
    public bool IsBitten { get; set; }
    public bool IsZombie { get; set; }
    public float ZombieTurnTimerHours { get; set; }

    // 人车耦合
    public int? VehicleId { get; set; }

    // 意见领袖（KOL）与追随者社会关系、开放式原创主张、势力物资池与外交权谋状态
    public bool IsKol { get; set; }
    public bool IsPlayerAppointedKol { get; set; }
    public KolIdeology Ideology { get; set; } = KolIdeology.None;
    /// <summary>
    /// KOL 结合自身职业、性格与灾情自由提出的原创主张名称（为空时回退至默认派系名）
    /// </summary>
    public string CustomDoctrineName { get; set; } = string.Empty;
    public string KolManifesto { get; set; } = string.Empty;
    /// <summary>
    /// KOL 由 AI 自由决定的行动偏置向量（驱动追随者切实按其原创主张行动，不局限固定模板）
    /// </summary>
    public Dictionary<ActionType, float>? CustomActionBiases { get; set; }
    public float KolInfluenceRadius { get; set; } = 46f;
    public int FollowerCount { get; set; }
    public float FactionSupplies { get; set; } // KOL 势力共享物资池（拉人太多耗尽将引发叛逃与饿死）
    public int? AlliedKolId { get; set; }      // 当前结盟的友好 KOL ID
    public int SabotageCount { get; set; }     // 发动陷害/暗算次数
    public int BetrayedCount { get; set; }     // 遭受敌对 KOL 陷害次数
    public int? FollowingKolId { get; set; }
    public float Allegiance { get; set; }

    // 交互共决 KOL 机制：倡议候选、同伴推举票池与婉拒带队意愿（有交互共识才成 KOL，无人响应则自然单干）
    public string ProposedInitiativeTitle { get; set; } = string.Empty;
    public string ProposedInitiativeManifesto { get; set; } = string.Empty;
    public HashSet<int> EndorserNpcIds { get; } = new();
    public bool DeclinedLeadership { get; set; }

    // 开放式自发制造与装备的抗灾武器/工具
    public CraftedTool? EquippedTool { get; set; }
    public int ToolsCraftedCount { get; set; }
    public int ToolSavesCount { get; set; }

    // 城市抗灾资料馆跨局两级索引学习与个人心得传授状态
    public bool HasStudiedArchive { get; set; }
    public string RequestedStudyCaseCode { get; set; } = string.Empty;
    public string StudiedArchiveCode { get; set; } = string.Empty;
    public string StudiedArchiveTitle { get; set; } = string.Empty;
    public string StudiedArchiveBrief { get; set; } = string.Empty;
    /// <summary>
    /// 一次性待消化原卷正文：仅在借阅后的下一次思考时短暂注入 AI 上下文，一旦消化出个人心得即刻清空卸卷！
    /// </summary>
    public string PendingArchiveDigestText { get; set; } = string.Empty;
    /// <summary>
    /// NPC 消化后真正内化的个人学习心得（硬上限 2 条，可跨代留存并传授给其他同伴，彻底告别原文膨胀）
    /// </summary>
    public List<string> PersonalInsights { get; } = new(2);
    public int TimesTaughtOthers { get; set; }
    public float LastFaceTeachSimHour { get; set; } = -99f;
    public int ArchiveStudyCount { get; set; }
    public bool ArchiveStudyPendingAiDigest { get; set; }

    // P3 直播冠名守护/暗流首领头衔（跨代老兵继承）
    public string SponsorTitle { get; set; } = string.Empty;
    public string SponsorNickname { get; set; } = string.Empty;

    // 物理留痕与跨世代考古状态
    public float LegacyActionLockTimer { get; set; }
    public bool HasCreatedRelicThisRun { get; set; }
    public List<string> DiscoveredRelicIds { get; } = new(4);
    public List<string> CarriedRelicIdsForArchive { get; } = new(4);

    // 第二期「暗流」隐藏破坏者与社区公决驱逐状态（HiddenMotive 严禁泄露给任何他人 Prompt！）
    public SaboteurMotive HiddenMotive { get; set; } = SaboteurMotive.None;
    public bool IsSaboteur => HiddenMotive != SaboteurMotive.None;
    public bool ParanoidAwakenedAfterBurst { get; set; }
    public bool IsExposedOrExpelled { get; set; }
    public int SuspicionScore { get; set; }
    public int SabotageActionsExecuted { get; set; }
    public int SabotageActionsWitnessed { get; set; }
    public int PoisonCluesPlanted { get; set; }
    public HashSet<int> AccusedByNpcIds { get; } = new();
    public Dictionary<int, int> AccuseVoteWeightsByNpc { get; } = new();
    public float LastSabotageSimHour { get; set; } = -99f;
    public float LastAccuseSimHour { get; set; } = -99f;

    // P1 NPC 动态增强：视觉与逻辑严格分离（仅渲染层读取，绝不参与物理距离/协同/目击/破坏判定！）
    public float VisualOffsetX { get; set; }
    public float VisualOffsetZ { get; set; }
    public float VisualHeadingX { get; set; }
    public float VisualHeadingZ { get; set; } = 1f;
    public bool HasVisualHeadingOverride { get; set; }
    public NpcVisualPose VisualPose { get; set; } = NpcVisualPose.Normal;
    public NpcTaskKind ActiveTaskKind { get; set; } = NpcTaskKind.None;
    /// <summary>
    /// 当前任务现场演出的真实秒数倒计时（确保在灾前配额锁小时期间，干活/检测/施救动画也能持续鲜活展示）
    /// </summary>
    public float TaskWorkAnimTimerSec { get; set; }
    /// <summary>
    /// 线索突破欢呼 / 全城大捷盛大欢庆的真实秒数倒计时（仅驱动纯视觉跳跃/挥手/彩环，严禁污染逻辑坐标）
    /// </summary>
    public float CelebrationAnimTimerSec { get; set; }
    public bool IsGrandCelebration { get; set; }

    /// <summary>
    /// 触发一次鲜明的现场任务执行演出（仅影响视觉姿态、手持工具配色与任务细环，严禁污染逻辑位置）
    /// </summary>
    public void TriggerTaskPerformance(NpcTaskKind kind, float durationSec = 20.0f)
    {
        if (kind == NpcTaskKind.None) return;
        ActiveTaskKind = kind;
        if (durationSec > TaskWorkAnimTimerSec)
            TaskWorkAnimTimerSec = durationSec;
        if (CelebrationAnimTimerSec <= 0f)
            VisualPose = NpcVisualPose.Working;
    }

    /// <summary>
    /// 触发线索攻克欢呼或全线破局盛大欢庆演出（纯 B 层表现）
    /// </summary>
    public void TriggerCelebration(bool isGrandVictory, float durationSec = 9.0f)
    {
        if (!IsAlive || HasEscapedRegion) return;
        if (isGrandVictory || !IsGrandCelebration)
            IsGrandCelebration = isGrandVictory;
        if (durationSec > CelebrationAnimTimerSec)
            CelebrationAnimTimerSec = durationSec;
        VisualPose = IsGrandCelebration ? NpcVisualPose.Celebrating : NpcVisualPose.Cheering;
    }

    // P1 调度唤醒与看门狗轻量状态（抵达加分 1 模拟小时限 1 次；L3 脱困重决策 0 扣时）
    public bool JustArrivedTarget { get; set; }
    public string JustArrivedLabel { get; set; } = string.Empty;
    public float LastArrivalBonusSimHour { get; set; } = -99f;
    public float IdleWaitSeconds { get; set; }
    public bool PendingStuckRecoveryThink { get; set; }
    public string PendingStuckRecoveryNote { get; set; } = string.Empty;

    // 跨轮次幸存者代际传承（0 = 本轮全新市民，>=1 = 上一轮生还并保留记忆回归的多世老兵）
    public int SurvivedGenerations { get; set; }
    public string VeteranBestToolHint { get; set; } = string.Empty;
    public List<string> VeteranLessons { get; } = new(4);

    // 可选特定性格 POV 主角与局内/跨局火种传承（严禁提供无敌/瞬移/跳过门禁特权）
    public bool IsPovProtagonist { get; set; }
    public Narrative.ProtagonistArchetype PovArchetype { get; set; } = Narrative.ProtagonistArchetype.None;
    public int TorchGeneration { get; set; }
    public string TorchVoiceStyle { get; set; } = string.Empty;
    public string TorchInheritedFromSummary { get; set; } = string.Empty;
    public string TorchEmberMessage { get; set; } = string.Empty;

    // 完全自主行走路线规划 + 动态危机碎片线索掌握状态
    public AutonomousMovePlan? MovePlan { get; set; }
    public List<string> KnownClues { get; } = new(6);
    public int? LastMetNpcId { get; set; }
    public float LastMetSimHour { get; set; } = -99f;
    public int CrisisContributionsCount { get; set; }

    public float ActiveBlastShield => (EquippedTool != null && EquippedTool.Durability > 0.01f) ? EquippedTool.BlastShielding : 0f;
    public float ActiveMedicalProtection => (EquippedTool != null && EquippedTool.Durability > 0.01f) ? EquippedTool.MedicalProtection : 0f;

    // 压缩记忆与 LLM 策略覆盖
    public List<MemoryEntry> Memories { get; } = new(6);
    public LLMDirective? ActiveDirective { get; set; }

    public void PushMemory(float simHour, string summary, float importance = 0.5f)
    {
        if (Memories.Count > 0 && Memories[0].Summary == summary) return;
        Memories.Insert(0, new MemoryEntry { SimHour = simHour, Summary = summary, Importance = importance });
        if (Memories.Count > 6) Memories.RemoveAt(Memories.Count - 1);
    }

    /// <summary>
    /// 写入一条精炼个人学习心得：
    /// 1) 自动裁剪 <= 36 字并清理首尾冗余空白/标点；
    /// 2) 使用字符二元组相似度（Bigram Jaccard + Overlap）拦截近义句重复占槽，杜绝同义老梗锁死 2/2 槽位；
    /// 3) 当 replaceIfSimilar=true（如本人刚研读新资料）且命中近义旧条时原地刷新置顶；
    /// 4) 当语义不同且槽位已满 2 条时，采用 FIFO 自动顶掉最旧一条，实现跨代知识新陈代谢。
    /// </summary>
    public bool PushPersonalInsight(string insight, bool replaceIfSimilar = false)
    {
        if (string.IsNullOrWhiteSpace(insight)) return false;
        string clean = NormalizeInsightText(insight);
        if (clean.Length < 4) return false;

        for (int i = 0; i < PersonalInsights.Count; i++)
        {
            if (AreInsightsTooSimilar(PersonalInsights[i], clean))
            {
                if (!replaceIfSimilar || PersonalInsights[i].Equals(clean, StringComparison.Ordinal))
                    return false;
                PersonalInsights.RemoveAt(i);
                PersonalInsights.Insert(0, clean);
                return true;
            }
        }

        PersonalInsights.Insert(0, clean);
        while (PersonalInsights.Count > 2)
            PersonalInsights.RemoveAt(PersonalInsights.Count - 1);
        return true;
    }

    public static string NormalizeInsightText(string insight)
    {
        string clean = insight.Trim().TrimStart('·', '•', '.', '-', ' ', '\t', '\u00A0');
        if (clean.Length > 36) clean = clean[..36].TrimEnd('，', '、', '；', '：', ',');
        return clean;
    }

    /// <summary>
    /// 基于字符二元组（Bigram）判断两条抗灾心得是否属于同一模因的近义复述
    /// </summary>
    public static bool AreInsightsTooSimilar(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        string ca = ExtractCoreInsightChars(a);
        string cb = ExtractCoreInsightChars(b);
        if (ca.Length == 0 || cb.Length == 0) return false;
        if (ca.Equals(cb, StringComparison.Ordinal)) return true;

        int minLen = Math.Min(ca.Length, cb.Length);
        if (minLen >= 6 && (ca.Contains(cb, StringComparison.Ordinal) || cb.Contains(ca, StringComparison.Ordinal)))
            return true;

        if (minLen < 2) return false;
        var setA = BuildBigrams(ca);
        var setB = BuildBigrams(cb);
        if (setA.Count == 0 || setB.Count == 0) return false;

        int inter = 0;
        foreach (var bg in setA)
            if (setB.Contains(bg)) inter++;

        int union = setA.Count + setB.Count - inter;
        float bigramJaccard = union > 0 ? (float)inter / union : 0f;
        float bigramOverlap = (float)inter / Math.Min(setA.Count, setB.Count);
        if (bigramJaccard >= 0.25f || bigramOverlap >= 0.40f)
            return true;

        // 兜底处理“语序调换/插入虚词”的近义复述：要求同时满足一定连词重合与较高实词字重合，防止误伤不同策略
        if (bigramOverlap >= 0.20f)
        {
            var charsA = BuildContentCharSet(ca);
            var charsB = BuildContentCharSet(cb);
            if (charsA.Count > 0 && charsB.Count > 0)
            {
                int cInter = 0;
                foreach (char ch in charsA)
                    if (charsB.Contains(ch)) cInter++;
                int cUnion = charsA.Count + charsB.Count - cInter;
                float charJaccard = cUnion > 0 ? (float)cInter / cUnion : 0f;
                if (charJaccard >= 0.52f)
                    return true;
            }
        }
        return false;
    }

    private static HashSet<char> BuildContentCharSet(string core)
    {
        const string stopChars = "的了和与在可也能应要须是以对向从并及将把用需";
        var set = new HashSet<char>(core.Length);
        for (int i = 0; i < core.Length; i++)
        {
            char c = core[i];
            if (stopChars.IndexOf(c) < 0)
                set.Add(c);
        }
        return set;
    }

    private static string ExtractCoreInsightChars(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static HashSet<string> BuildBigrams(string core)
    {
        var set = new HashSet<string>(Math.Max(1, core.Length - 1), StringComparer.Ordinal);
        for (int i = 0; i < core.Length - 1; i++)
            set.Add(core.Substring(i, 2));
        return set;
    }
}
