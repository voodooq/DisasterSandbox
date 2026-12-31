namespace Core.Simulation.Agents;

public enum VehicleType
{
    PrivateCar,
    EvacuationBus,
    EmergencyRescue,
    OffRoad
}

/// <summary>
/// 车辆型号规格定义：按真实车型（.glb 模型 ID）自动决定车辆大类、最大核载人数（含司机）、车速与油箱容量
/// </summary>
public readonly record struct VehicleModelSpec(
    string ModelId,
    string DisplayName,
    VehicleType Type,
    int MaxCapacity,
    float FreeSpeedMps,
    float RoadLoadEquivalent,
    bool CanUseOffRoad,
    bool HasPriorityRightOfWay,
    float MaxFuel,
    float FuelBurnPerMeter);

public static class VehicleModelCatalog
{
    private static readonly Dictionary<string, VehicleModelSpec> SpecsByModelId = new(StringComparer.OrdinalIgnoreCase)
    {
        // 家用 / 民用轿车类
        ["sedan"]        = new("sedan",        "三厢轿车",     VehicleType.PrivateCar,      MaxCapacity: 5, FreeSpeedMps: 16.0f, RoadLoadEquivalent: 1.0f, CanUseOffRoad: false, HasPriorityRightOfWay: false, MaxFuel: 100f, FuelBurnPerMeter: 0.0065f),
        ["sedan-sports"] = new("sedan-sports", "双门跑车",     VehicleType.PrivateCar,      MaxCapacity: 2, FreeSpeedMps: 18.5f, RoadLoadEquivalent: 0.95f, CanUseOffRoad: false, HasPriorityRightOfWay: false, MaxFuel: 85f,  FuelBurnPerMeter: 0.0078f),
        ["taxi"]         = new("taxi",         "出租车",       VehicleType.PrivateCar,      MaxCapacity: 5, FreeSpeedMps: 16.2f, RoadLoadEquivalent: 1.0f, CanUseOffRoad: false, HasPriorityRightOfWay: false, MaxFuel: 110f, FuelBurnPerMeter: 0.0064f),

        // 越野 / 载货类
        ["suv"]          = new("suv",          "越野SUV",      VehicleType.OffRoad,         MaxCapacity: 7, FreeSpeedMps: 15.2f, RoadLoadEquivalent: 1.15f, CanUseOffRoad: true,  HasPriorityRightOfWay: false, MaxFuel: 125f, FuelBurnPerMeter: 0.0070f),
        ["truck"]        = new("truck",        "货运卡车",     VehicleType.OffRoad,         MaxCapacity: 3, FreeSpeedMps: 13.0f, RoadLoadEquivalent: 1.65f, CanUseOffRoad: true,  HasPriorityRightOfWay: false, MaxFuel: 160f, FuelBurnPerMeter: 0.0075f),

        // 应急救援特种车辆类
        ["ambulance"]    = new("ambulance",    "医疗救护车",   VehicleType.EmergencyRescue, MaxCapacity: 4, FreeSpeedMps: 18.0f, RoadLoadEquivalent: 1.35f, CanUseOffRoad: false, HasPriorityRightOfWay: true,  MaxFuel: 145f, FuelBurnPerMeter: 0.0060f),
        ["police"]       = new("police",       "巡逻警车",     VehicleType.EmergencyRescue, MaxCapacity: 4, FreeSpeedMps: 18.5f, RoadLoadEquivalent: 1.15f, CanUseOffRoad: false, HasPriorityRightOfWay: true,  MaxFuel: 135f, FuelBurnPerMeter: 0.0062f),
        ["firetruck"]    = new("firetruck",    "消防救援车",   VehicleType.EmergencyRescue, MaxCapacity: 6, FreeSpeedMps: 16.5f, RoadLoadEquivalent: 1.75f, CanUseOffRoad: false, HasPriorityRightOfWay: true,  MaxFuel: 170f, FuelBurnPerMeter: 0.0066f),

        // 团体疏散中巴 / 商务面包车
        ["van"]          = new("van",          "商务疏散中巴", VehicleType.EvacuationBus,   MaxCapacity: 9, FreeSpeedMps: 14.0f, RoadLoadEquivalent: 1.45f, CanUseOffRoad: false, HasPriorityRightOfWay: true,  MaxFuel: 155f, FuelBurnPerMeter: 0.0063f)
    };

    public static IReadOnlyCollection<VehicleModelSpec> AllSpecs => SpecsByModelId.Values;

    public static string GetDefaultModelId(VehicleType type) => type switch
    {
        VehicleType.EvacuationBus   => "van",
        VehicleType.EmergencyRescue => "firetruck",
        VehicleType.OffRoad         => "suv",
        _                           => "sedan"
    };

    public static VehicleModelSpec Resolve(string? modelId, VehicleType fallbackType = VehicleType.PrivateCar)
    {
        if (!string.IsNullOrWhiteSpace(modelId) && SpecsByModelId.TryGetValue(modelId.Trim(), out var spec))
            return spec;
        return SpecsByModelId[GetDefaultModelId(fallbackType)];
    }

    public static int GetMaxCapacityForModel(string? modelId, VehicleType fallbackType = VehicleType.PrivateCar) =>
        Resolve(modelId, fallbackType).MaxCapacity;
}

public sealed class VehicleAgent
{
    public int Id { get; init; }
    public VehicleType Type { get; init; }
    /// <summary>
    /// 具体车辆型号标识（对应 3D 模型文件名，如 sedan / sedan-sports / taxi / suv / truck / ambulance / police / firetruck / van）
    /// </summary>
    public string ModelId { get; init; } = "sedan";
    public string ModelDisplayName { get; init; } = "三厢轿车";
    /// <summary>
    /// 按车辆型号自动核定的最大乘坐人数上限（含 1 名成年驾驶人，严禁超载）
    /// </summary>
    public int Capacity { get; init; }
    public float FreeSpeedMps { get; init; }
    public float RoadLoadEquivalent { get; init; }
    public bool CanUseOffRoad { get; init; }
    public bool HasPriorityRightOfWay { get; init; }

    public int CurrentEdgeId { get; set; } = -1;
    public int PreviousNodeId { get; set; } = -1;
    public int LaneSlot { get; set; }
    public float EdgeProgress { get; set; } // [0, 1]
    public float X { get; set; }
    public float Z { get; set; }
    public float HeadingX { get; set; }
    public float HeadingZ { get; set; } = -1f;
    public float CurrentSpeedMps { get; set; }
    public bool IsEvacuating { get; set; }

    // 路口过弯平滑插值状态（防止切换道路边时坐标与朝向硬跳）
    public float TurnBlend { get; set; } = 1f;
    public float TurnStartX { get; set; }
    public float TurnStartZ { get; set; }
    public float TurnStartDirX { get; set; }
    public float TurnStartDirZ { get; set; } = -1f;

    public bool IsAbandoned { get; set; }
    public bool OutOfFuel { get; set; }
    public bool IsDestroyed { get; set; }
    public float MaxFuel { get; init; } = 100f;
    public float Fuel { get; set; } = 100f;
    /// <summary>
    /// 真实物理尺度耗油率（私家车满油 100 约可行驶 ~15km，避免旧值 0.065 导致开局 70 秒全城车辆跑干油集体变路障）
    /// </summary>
    public float FuelBurnPerMeter { get; init; } = 0.0065f;
    public float FuelRatio => MaxFuel > 0f ? Math.Clamp(Fuel / MaxFuel, 0f, 1f) : 0f;
    public int ZombiesRammed { get; set; }
    public float StuckSeconds { get; set; }
    // 双车道变道冷却（杜绝两车并行时左右乒乓横移哆嗦）
    public float LaneChangeCooldownSec { get; set; }
    public List<int> PassengerIds { get; } = new();
    public int RemainingSeats => Math.Max(0, Capacity - PassengerIds.Count);

    /// <summary>
    /// 严格按本车型核载上限登车（防重复与防超载）
    /// </summary>
    public bool TryBoardPassenger(int npcId)
    {
        if (PassengerIds.Contains(npcId)) return true;
        if (PassengerIds.Count >= Capacity) return false;
        PassengerIds.Add(npcId);
        return true;
    }

    /// <summary>
    /// 乘客指定的精准导航目的地（医院/超市/资料馆/停机坪/目标同伴/自由坐标），用于驾车高效直达并在抵达后自动靠边下车操作
    /// </summary>
    public float? DestinationX { get; set; }
    public float? DestinationZ { get; set; }
    public int? DestinationNpcId { get; set; }
    public string DestinationLabel { get; set; } = string.Empty;
    public bool HasAssignedDestination => DestinationX.HasValue && DestinationZ.HasValue;

    public void ClearDestination()
    {
        DestinationX = null;
        DestinationZ = null;
        DestinationNpcId = null;
        DestinationLabel = string.Empty;
    }

    public static VehicleAgent Create(int id, VehicleType type, float x, float z) =>
        CreateByModel(id, VehicleModelCatalog.GetDefaultModelId(type), x, z);

    public static VehicleAgent CreateByModel(int id, string modelId, float x, float z)
    {
        var spec = VehicleModelCatalog.Resolve(modelId);
        return new VehicleAgent
        {
            Id = id,
            Type = spec.Type,
            ModelId = spec.ModelId,
            ModelDisplayName = spec.DisplayName,
            Capacity = spec.MaxCapacity,
            FreeSpeedMps = spec.FreeSpeedMps,
            RoadLoadEquivalent = spec.RoadLoadEquivalent,
            CanUseOffRoad = spec.CanUseOffRoad,
            HasPriorityRightOfWay = spec.HasPriorityRightOfWay,
            MaxFuel = spec.MaxFuel,
            Fuel = spec.MaxFuel,
            FuelBurnPerMeter = spec.FuelBurnPerMeter,
            X = x,
            Z = z
        };
    }
}
