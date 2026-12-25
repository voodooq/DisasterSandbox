namespace Core.Simulation.World;

/// <summary>
/// NPC 自发建造的抗灾掩体/避难设施物理类型（名称完全由 AI 自由创意命名，类型决定主导物理防护专长）
/// </summary>
public enum ShelterKind : byte
{
    Bunker = 0,        // 加固防空洞/地下掩体：极强防爆/防冲击/防空袭/防陨石，兼顾中等防火保暖
    BioHermetic = 1,   // 密闭防毒隔离舱：极强防毒雾/瘟疫/酸雨/生物孢子，需维护过滤与储粮
    ThermalCamp = 2,   // 保温/隔热防灾营地：极强抗极寒热浪、降低休整耗粮，兼顾一般遮蔽
    FirebreakFort = 3  // 防火防尸堡垒：极强防火阻烟、大幅阻隔僵尸扑咬与掠夺者强闯
}

/// <summary>
/// 掩体所抵御的物理灾害通道
/// </summary>
public enum ShelterThreatChannel : byte
{
    Fire = 0,
    BlastKinetic = 1,
    ToxicBio = 2,
    Thermal = 3,
    ZombieMelee = 4
}

/// <summary>
/// AI 自主发起的防空洞/庇护所建造、入住、加固维修或公共存粮指令
/// </summary>
public readonly record struct ShelterActionOrder(
    string ActionType, // build / enter / reinforce / stock_food
    string? Name,
    ShelterKind Kind,
    int? ShelterId,
    float FoodDays);

/// <summary>
/// 由 NPC 自主消耗物资/工具/人力建成的真实物理避难设施（如防空洞、隔离舱、地下掩体、防火堡垒）：
/// - 拥有真实地图坐标、庇护半径、容量上限、结构耐久与公共应急粮仓；
/// - 可被多人共享与协作加固，抵御强灾时会真实损耗耐久，无人维修或断粮同样会失守！
/// </summary>
public sealed class BuiltShelter
{
    public int Id { get; init; }
    public string Name { get; set; } = "简易防空洞";
    public ShelterKind Kind { get; init; } = ShelterKind.Bunker;
    public int BuilderNpcId { get; init; }
    public string BuilderName { get; init; } = string.Empty;
    public string BuilderOccupation { get; init; } = string.Empty;
    public float BuiltAtSimHour { get; init; }

    public float X { get; init; }
    public float Z { get; init; }
    public float Radius { get; set; } = 16f;
    public int Capacity { get; set; } = 8;

    /// <summary>
    /// 结构完整度 [0, 1]：承受高危灾场时持续损耗，归零即坍塌失效
    /// </summary>
    public float Integrity { get; set; } = 1.0f;
    /// <summary>
    /// 基础工程防护等级 [0.50, 0.92]：受建造者专业背景、工具与同伴加固次数影响
    /// </summary>
    public float ProtectionLevel { get; set; } = 0.72f;
    /// <summary>
    /// 掩体公共储粮（天份）：入住者在个人粮不足时可取用，彻底耗尽仍会饿死
    /// </summary>
    public float StoredFoodDays { get; set; }
    public int ReinforceCount { get; set; }
    public int OccupantCount { get; set; }
    public int PeakOccupants { get; set; }
    public bool IsOperational => Integrity > 0.05f;

    public string GetKindLabel() => Kind switch
    {
        ShelterKind.Bunker        => "加固防空洞",
        ShelterKind.BioHermetic   => "密闭防毒舱",
        ShelterKind.ThermalCamp   => "抗寒隔热营",
        ShelterKind.FirebreakFort => "防火防尸堡",
        _                         => "避难掩体"
    };

    /// <summary>
    /// 计算本掩体对特定物理灾害通道的实际减伤比例 [0, 0.88]（随耐久度衰减）
    /// </summary>
    public float GetMitigation(ShelterThreatChannel channel)
    {
        if (!IsOperational) return 0f;
        float healthFactor = 0.45f + 0.55f * Math.Clamp(Integrity, 0f, 1f);
        float specialty = (Kind, channel) switch
        {
            (ShelterKind.Bunker, ShelterThreatChannel.BlastKinetic)   => 1.00f,
            (ShelterKind.Bunker, ShelterThreatChannel.Fire)           => 0.78f,
            (ShelterKind.Bunker, ShelterThreatChannel.Thermal)        => 0.76f,
            (ShelterKind.Bunker, ShelterThreatChannel.ZombieMelee)    => 0.80f,
            (ShelterKind.Bunker, ShelterThreatChannel.ToxicBio)       => 0.58f,

            (ShelterKind.BioHermetic, ShelterThreatChannel.ToxicBio)      => 1.00f,
            (ShelterKind.BioHermetic, ShelterThreatChannel.Thermal)       => 0.72f,
            (ShelterKind.BioHermetic, ShelterThreatChannel.Fire)          => 0.52f,
            (ShelterKind.BioHermetic, ShelterThreatChannel.BlastKinetic)  => 0.50f,
            (ShelterKind.BioHermetic, ShelterThreatChannel.ZombieMelee)   => 0.75f,

            (ShelterKind.ThermalCamp, ShelterThreatChannel.Thermal)       => 1.00f,
            (ShelterKind.ThermalCamp, ShelterThreatChannel.ToxicBio)      => 0.62f,
            (ShelterKind.ThermalCamp, ShelterThreatChannel.Fire)          => 0.55f,
            (ShelterKind.ThermalCamp, ShelterThreatChannel.BlastKinetic)  => 0.52f,
            (ShelterKind.ThermalCamp, ShelterThreatChannel.ZombieMelee)   => 0.58f,

            (ShelterKind.FirebreakFort, ShelterThreatChannel.Fire)        => 1.00f,
            (ShelterKind.FirebreakFort, ShelterThreatChannel.ZombieMelee) => 0.96f,
            (ShelterKind.FirebreakFort, ShelterThreatChannel.BlastKinetic)=> 0.72f,
            (ShelterKind.FirebreakFort, ShelterThreatChannel.Thermal)     => 0.65f,
            (ShelterKind.FirebreakFort, ShelterThreatChannel.ToxicBio)    => 0.55f,

            _ => 0.55f
        };

        return Math.Clamp(ProtectionLevel * specialty * healthFactor, 0f, 0.88f);
    }

    public static ShelterKind ParseKind(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "bio" or "hermetic" or "bio_hermetic" or "medical" or "cleanroom" => ShelterKind.BioHermetic,
        "thermal" or "camp" or "thermal_camp" or "warm" or "insulation"   => ShelterKind.ThermalCamp,
        "fire" or "firebreak" or "fort" or "fortress" or "wall"           => ShelterKind.FirebreakFort,
        _                                                                 => ShelterKind.Bunker
    };
}
