namespace Core.Simulation.Agents;

public enum AgentRole
{
    Civilian,
    Doctor,
    Police,
    Engineer,
    CommunityLeader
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
    Starvation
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

public sealed class LLMDirective
{
    public float ActiveUntilHour { get; init; }
    public string GoalTag { get; init; } = string.Empty;
    public string SpeechBubble { get; init; } = string.Empty;
    public string InnerMonologue { get; init; } = string.Empty;
    public float BroadcastConfidence { get; init; }
    public Dictionary<ActionType, float> ActionBiases { get; init; } = new();
}

public sealed class NPCAgent
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public AgentRole Role { get; init; }
    /// <summary>
    /// 细粒度中文社会职业身份（如“急诊科医生”“外卖骑手”“自媒体博主”“超市老板”）
    /// </summary>
    public string Occupation { get; init; } = "市民";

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
    public DeathCause CauseOfDeath { get; set; } = DeathCause.None;
    public bool InSafeZone { get; set; }

    // 认知信念
    public float DisasterConfidence { get; set; } = 0.08f;
    public float PerceivedSeverity { get; set; } = 0.75f;
    public float EstimatedHoursLeft { get; set; } = 24f;

    // 瘟疫 SEIR 状态
    public HealthInfectionState InfectionState { get; set; } = HealthInfectionState.Susceptible;
    public float InfectionTimerHours { get; set; }

    // 僵尸转化状态
    public bool IsBitten { get; set; }
    public bool IsZombie { get; set; }
    public float ZombieTurnTimerHours { get; set; }

    // 人车耦合
    public int? VehicleId { get; set; }

    // 意见领袖（KOL）与追随者社会关系、势力物资池与外交权谋状态
    public bool IsKol { get; set; }
    public bool IsPlayerAppointedKol { get; set; }
    public KolIdeology Ideology { get; set; } = KolIdeology.None;
    public string KolManifesto { get; set; } = string.Empty;
    public float KolInfluenceRadius { get; set; } = 46f;
    public int FollowerCount { get; set; }
    public float FactionSupplies { get; set; } // KOL 势力共享物资池（拉人太多耗尽将引发叛逃与饿死）
    public int? AlliedKolId { get; set; }      // 当前结盟的友好 KOL ID
    public int SabotageCount { get; set; }     // 发动陷害/暗算次数
    public int BetrayedCount { get; set; }     // 遭受敌对 KOL 陷害次数
    public int? FollowingKolId { get; set; }
    public float Allegiance { get; set; }

    // 压缩记忆与 LLM 策略覆盖
    public List<MemoryEntry> Memories { get; } = new(6);
    public LLMDirective? ActiveDirective { get; set; }

    public void PushMemory(float simHour, string summary, float importance = 0.5f)
    {
        if (Memories.Count > 0 && Memories[0].Summary == summary) return;
        Memories.Insert(0, new MemoryEntry { SimHour = simHour, Summary = summary, Importance = importance });
        if (Memories.Count > 6) Memories.RemoveAt(Memories.Count - 1);
    }
}
