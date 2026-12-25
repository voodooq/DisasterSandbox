namespace Core.Simulation.Agents;

public enum VehicleType
{
    PrivateCar,
    EvacuationBus,
    EmergencyRescue,
    OffRoad
}

public sealed class VehicleAgent
{
    public int Id { get; init; }
    public VehicleType Type { get; init; }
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
    public List<int> PassengerIds { get; } = new();

    public static VehicleAgent Create(int id, VehicleType type, float x, float z) => type switch
    {
        VehicleType.EvacuationBus => new VehicleAgent
        {
            Id = id, Type = type, Capacity = 40, FreeSpeedMps = 13f,
            RoadLoadEquivalent = 2.2f, CanUseOffRoad = false, HasPriorityRightOfWay = true,
            MaxFuel = 180f, Fuel = 180f, FuelBurnPerMeter = 0.0062f,
            X = x, Z = z
        },
        VehicleType.EmergencyRescue => new VehicleAgent
        {
            Id = id, Type = type, Capacity = 4, FreeSpeedMps = 18f,
            RoadLoadEquivalent = 1.5f, CanUseOffRoad = false, HasPriorityRightOfWay = true,
            MaxFuel = 160f, Fuel = 160f, FuelBurnPerMeter = 0.0060f,
            X = x, Z = z
        },
        VehicleType.OffRoad => new VehicleAgent
        {
            Id = id, Type = type, Capacity = 4, FreeSpeedMps = 15f,
            RoadLoadEquivalent = 1.1f, CanUseOffRoad = true, HasPriorityRightOfWay = false,
            MaxFuel = 125f, Fuel = 125f, FuelBurnPerMeter = 0.0070f,
            X = x, Z = z
        },
        _ => new VehicleAgent
        {
            Id = id, Type = VehicleType.PrivateCar, Capacity = 4, FreeSpeedMps = 16f,
            RoadLoadEquivalent = 1.0f, CanUseOffRoad = false, HasPriorityRightOfWay = false,
            MaxFuel = 100f, Fuel = 100f, FuelBurnPerMeter = 0.0065f,
            X = x, Z = z
        }
    };
}
