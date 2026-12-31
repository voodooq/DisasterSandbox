using Core.Simulation.Config;
using Core.Simulation.Traffic;

namespace Core.Simulation.World;

/// <summary>
/// 地理功能分区，由南向北及由内向外自然过渡：中心矩形公园 -> 正交城市核心 CBD -> 郊区乡村 -> 旷野丘陵 -> 北部山脉与避难高地
/// </summary>
public enum ZoneType : byte
{
    UrbanCore = 0,
    CentralPark = 1,
    SuburbanRural = 2,
    Wilderness = 3,
    MountainSafeZone = 4
}

/// <summary>
/// 建筑类型，对应不同 Kenney 模型集合与体量缩放
/// </summary>
public enum BuildingKind : byte
{
    Skyscraper = 0,     // CBD 商业摩天楼
    Commercial = 1,     // 城区商业/办公/医院/超市楼
    SuburbanHouse = 2,  // 郊区/乡村独栋民居
    MountainShelter = 3 // 北山避难营地应急站
}

/// <summary>
/// 单栋建筑的统一空间占位记录（按矩形街区网格生成，朝向严格锁定 0°/90°/180°/270° 且距路缘退让 >= 4m）
/// </summary>
public readonly record struct BuildingFootprint(
    int Id,
    BuildingKind Kind,
    int VariantIndex,
    float CenterX,
    float CenterZ,
    float BaseY,
    float HalfWidth,
    float HalfDepth,
    float Scale,
    float RotationY,
    bool IsSupermarket,
    bool IsHospital,
    bool IsPharmacy = false,
    bool IsWorkshop = false
);

/// <summary>
/// 树木点位（中央矩形公园、街区绿化带、郊区林带、旷野与北山松林）
/// </summary>
public readonly record struct TreePlacement(
    float X,
    float Y,
    float Z,
    float Scale,
    float RotationY,
    bool IsLarge
);

/// <summary>
/// 正交方格街区制单格道路瓦片（4-bit 邻接位掩码驱动 Kenney City Kit Roads 模块化自动拼路，零重叠零 Z-Fighting）
/// </summary>
public readonly record struct OrthogonalRoadTile(
    int GridX,
    int GridZ,
    float CenterX,
    float CenterZ,
    byte BitMask,      // N=1 (-Z), E=2 (+X), S=4 (+Z), W=8 (-X)
    RoadType Type,
    bool IsCrosswalk,
    bool IsUrbanCore
);

/// <summary>
/// 正交方格街区制城市空间规划单一数据源（Single Source of Truth）：
/// - 统一网格步长 RoadTileSize = 20m，彻底取消 45° 斜路与八边形折环，全部路口严格落在正交网格中心；
/// - 包含中央矩形公园广场（城市抗灾资料馆）、东西/南北十字主干道、矩形外环大道、间距 3~4 格（60~80m）的疏朗街区、
///   笔直向北通往北山安全区的正交通道，以及一条垂直连向东南郊区固定停机坪的专用支路；
/// - 建筑按矩形街区网格布局，朝向严格锁定 0°/90°/180°/270° 面朝最近街道，外墙距路缘退让 >= 4.0m。
/// </summary>
public sealed class CityLayout
{
    public const float RoadTileSize = 20.0f;
    public const byte DirNorth = 1; // -Z
    public const byte DirEast  = 2; // +X
    public const byte DirSouth = 4; // +Z
    public const byte DirWest  = 8; // -X

    public float MapSize { get; }
    public float HalfSize { get; }
    public float SafeZoneZ { get; }
    public float WildernessStartZ { get; }
    public float UrbanCenterZ { get; }
    public float BeltwayRadiusX { get; }
    public float BeltwayRadiusZ { get; }
    public float RoundaboutRadius { get; }

    public int CenterGridZ { get; }
    public int ParkHalfExtentGrid { get; } = 1; // 中央公园占 gx∈[-1..+1], gz∈[centerGz-1..centerGz+1]（60m×60m）
    public int OuterRingHalfXGrid { get; }
    public int OuterRingHalfZGrid { get; }
    public int NorthRingGridZ { get; }
    public int SouthRingGridZ { get; }
    public int SafeCampGridZ { get; }
    public int SlopeBottomGridZ { get; }
    public int SlopeTopGridZ { get; }
    public float SlopeFootZ { get; }
    public float SlopeTopZ { get; }
    public float SafeCampPlateauY { get; }

    // V2 背山面海立体微缩沙盘：东北高台岬角停机坪 + 东南海岸斜坡与海湾几何参数
    public const float SeaLevelBaseY = 0.0f;
    public const float DeepWaterThresholdY = -0.9f;
    public const float DioramaSkirtBottomY = -28.0f;
    public float CoastlineBaseSum { get; }
    public float HelipadRampStartX { get; }
    public float HelipadRampEndX { get; }
    public float HelipadPlateauZ { get; }

    public RoadGraph Roads { get; }
    public List<OrthogonalRoadTile> RoadTiles { get; } = new();
    public List<BuildingFootprint> Buildings { get; } = new();
    public List<TreePlacement> Trees { get; } = new();

    public (float X, float Z) CentralParkCenter { get; private set; }
    public (float X, float Z) CenterSquarePoint => (CentralParkCenter.X, MathF.Min(HalfSize - 24f, CentralParkCenter.Z + 22f));
    public (float X, float Z) LibraryPoint { get; private set; }
    public (float X, float Z) SupermarketPoint { get; private set; }
    public (float X, float Z) HospitalPoint { get; private set; }
    public (float X, float Z) PharmacyPoint { get; private set; }
    public (float X, float Z) WorkshopPoint { get; private set; }
    public (float X, float Z) PowerStationPoint => (HelipadPoint.X + 15.5f, HelipadPoint.Z - 11.5f);
    public (float X, float Z) RadarStationPoint { get; private set; }

    /// <summary>
    /// 全系统统一地标坐标解析器（将 center 广场集散点与 library 资料馆物理分离 22m，并支持方案 B 全部 8 大地标）
    /// </summary>
    public bool TryResolveLandmarkPoint(string landmark, out float x, out float z, float helipadX = 0f, float helipadZ = 0f, bool hasHelipad = false)
    {
        float half = HalfSize;
        switch ((landmark ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "library":
                x = LibraryPoint.X; z = LibraryPoint.Z; return true;
            case "center":
                var cp = CenterSquarePoint;
                x = cp.X; z = cp.Z; return true;
            case "hospital":
                x = HospitalPoint.X; z = HospitalPoint.Z; return true;
            case "pharmacy":
            case "drugstore":
                x = PharmacyPoint.X; z = PharmacyPoint.Z; return true;
            case "workshop":
            case "garage":
                x = WorkshopPoint.X; z = WorkshopPoint.Z; return true;
            case "power_station":
            case "power":
            case "tower":
                x = PowerStationPoint.X; z = PowerStationPoint.Z; return true;
            case "radar_station":
            case "radar":
            case "coast_station":
                x = RadarStationPoint.X; z = RadarStationPoint.Z; return true;
            case "supermarket":
                x = SupermarketPoint.X; z = SupermarketPoint.Z; return true;
            case "helipad":
                x = hasHelipad ? helipadX : HelipadPoint.X;
                z = hasHelipad ? helipadZ : HelipadPoint.Z;
                return true;
            case "north_camp":
                x = 0f; z = SafeZoneZ - 24f; return true;
            case "south_gate":
                x = 0f; z = half * 0.85f; return true;
            case "east_suburb":
                x = half * 0.85f; z = UrbanCenterZ;
                if (IsInDeepWater(x, z))
                    x = MathF.Min(x, BeltwayRadiusX + 18f);
                return true;
            case "west_suburb":
                x = -half * 0.85f; z = UrbanCenterZ; return true;
            default:
                x = 0f; z = 0f; return false;
        }
    }
    /// <summary>
    /// 城郊平坦空地的固定应急停机坪坐标与拍平地面基准高度（唯一可乘机脱离受灾城市的固定枢纽）
    /// </summary>
    public (float X, float Z) HelipadPoint { get; private set; }
    public float HelipadBaseY { get; private set; }
    public List<(float X, float Z)> SafeZoneCamps { get; } = new();
    public List<(float X, float Z)> ResidentialSidewalkSpawns { get; } = new();

    private readonly float _seedPhaseX;
    private readonly float _seedPhaseZ;
    private readonly Dictionary<(int Gx, int Gz), int> _roadTileLookup = new();
    private const int BuildingGridRes = 32;
    private readonly List<int>[] _buildingBuckets = new List<int>[BuildingGridRes * BuildingGridRes];

    private CityLayout(WorldScaleConfig config)
    {
        MapSize = config.MapSizeMeters;
        HalfSize = MapSize * 0.5f;

        // 依据地图尺寸计算严格对齐 20m 网格的矩形街区边界（街区间距恒定保持 3~4 格 = 60~80m）
        CenterGridZ = (int)MathF.Round((HalfSize * 0.14f) / RoadTileSize);
        UrbanCenterZ = CenterGridZ * RoadTileSize;
        CentralParkCenter = (0f, UrbanCenterZ);
        RoundaboutRadius = 2.0f * RoadTileSize; // 40m（内环广场大道中心线）

        (OuterRingHalfXGrid, OuterRingHalfZGrid) = config.Preset switch
        {
            WorldPreset.LargeMetropolis => (14, 11),
            WorldPreset.MediumCity      => (10, 8),
            _                           => (6, 5)
        };

        NorthRingGridZ = CenterGridZ - OuterRingHalfZGrid;
        SouthRingGridZ = CenterGridZ + OuterRingHalfZGrid;
        BeltwayRadiusX = OuterRingHalfXGrid * RoadTileSize;
        BeltwayRadiusZ = OuterRingHalfZGrid * RoadTileSize;

        WildernessStartZ = (NorthRingGridZ - 1) * RoadTileSize - RoadTileSize * 0.5f;
        SafeZoneZ = -HalfSize * 0.64f;

        // 预先锚定北山山顶水平营地平台与 2 格（40m）纯直道均匀缓坡区间：
        // 保证所有路口/弯道严格落在“城区平地(y=0)”或“北山山顶水平平台(y=5.0m)”上，坡带内零路口、零阶梯！
        int maxGridForNorth = (int)MathF.Floor((HalfSize - 32f) / RoadTileSize);
        SafeCampGridZ = Math.Max(-maxGridForNorth, WorldToGrid(SafeZoneZ - (HalfSize + SafeZoneZ) * 0.36f));
        if (SafeCampGridZ > NorthRingGridZ - 3)
            SafeCampGridZ = NorthRingGridZ - 3;
        SlopeTopGridZ = SafeCampGridZ + 1;
        SlopeBottomGridZ = SafeCampGridZ + 2;
        SlopeTopZ = GridToWorld(SafeCampGridZ) + RoadTileSize * 0.5f;
        SlopeFootZ = GridToWorld(SlopeBottomGridZ) + RoadTileSize * 0.5f;
        SafeCampPlateauY = 5.0f; // 柔和收束至 4.5m~5.5m 区间：2 格 40m 呈均匀 7.13° 舒适缓坡！

        var rng = new Random(config.Seed ^ 0x3C6EF372);
        _seedPhaseX = (float)rng.NextDouble() * 100f;
        _seedPhaseZ = (float)rng.NextDouble() * 100f;

        for (int i = 0; i < _buildingBuckets.Length; i++)
            _buildingBuckets[i] = new List<int>(4);

        // 东北高台岬角停机坪（垫出 +9.5m 岩石平台承载直升机与红色通讯铁塔，留出东南整片海岸斜坡与树脂海湾！）
        int helipadGx = Math.Min((int)MathF.Floor((HalfSize - 50f) / RoadTileSize), OuterRingHalfXGrid + 4);
        int helipadGz = NorthRingGridZ + 1; // 位于北外环内侧一格（严格处于 y=0 城区平地东延线）
        float hx = helipadGx * RoadTileSize;
        float hz = helipadGz * RoadTileSize;
        HelipadPoint = (hx, hz);
        HelipadBaseY = 9.5f; // +8m ~ +12m 东北高台岩石岬角平台
        HelipadRampStartX = GridToWorld(OuterRingHalfXGrid) + RoadTileSize * 0.5f;
        HelipadRampEndX = hx - 22.0f;
        HelipadPlateauZ = hz;

        // 东南正弦海岸线基准（以真正的东南外环角 OuterRingHalfXGrid + SouthRingGridZ 为基点再外推 118m，确保大/中/小三档预设全部路格与建筑零踩水！）
        CoastlineBaseSum = (OuterRingHalfXGrid + SouthRingGridZ) * RoadTileSize + 118.0f;

        Roads = new RoadGraph();
        BuildOrthogonalRoadNetwork(config, helipadGx, helipadGz);
        BuildRectangularBlockBuildings(config, rng);
        IndexBuildingsIntoBuckets();
        SelectSafeRadarStationPoint();
        BuildTrees(config, rng);
        Roads.RebuildEvacuationRouting();
    }

    public static CityLayout Build(WorldScaleConfig config) => new(config);

    public static float GridToWorld(int g) => g * RoadTileSize;
    public static int WorldToGrid(float coord) => (int)MathF.Round(coord / RoadTileSize);

    public bool TryGetRoadTile(int gx, int gz, out OrthogonalRoadTile tile)
    {
        if (_roadTileLookup.TryGetValue((gx, gz), out int idx))
        {
            tile = RoadTiles[idx];
            return true;
        }
        tile = default;
        return false;
    }

    public ZoneType ClassifyZone(float x, float z)
    {
        if (z <= SafeZoneZ) return ZoneType.MountainSafeZone;
        if (z <= WildernessStartZ) return ZoneType.Wilderness;

        // 中央矩形公园广场（内环大道内缘 [-30m, +30m] × [centerZ-30m, centerZ+30m]）
        float parkHalfM = (ParkHalfExtentGrid + 0.5f) * RoadTileSize;
        if (MathF.Abs(x - CentralParkCenter.X) <= parkHalfM && MathF.Abs(z - CentralParkCenter.Z) <= parkHalfM)
            return ZoneType.CentralPark;

        // 矩形外环大道以内为城市核心 CBD
        float coreHalfX = (OuterRingHalfXGrid + 0.5f) * RoadTileSize;
        float coreNorthZ = (NorthRingGridZ - 0.5f) * RoadTileSize;
        float coreSouthZ = (SouthRingGridZ + 0.5f) * RoadTileSize;
        if (MathF.Abs(x) <= coreHalfX && z >= coreNorthZ && z <= coreSouthZ)
            return ZoneType.UrbanCore;

        return ZoneType.SuburbanRural;
    }

    /// <summary>
    /// 东南正弦海岸线判据：返回当前 (x, z) 距离海岸线（入海为正）的有符号距离（米）
    /// </summary>
    public float SampleSignedCoastDistance(float x, float z)
    {
        float wave = MathF.Sin((x - z) * 0.017f + _seedPhaseX) * 16.0f
                   + MathF.Cos((x + z) * 0.009f + _seedPhaseZ) * 8.0f;
        return (x + z) - (CoastlineBaseSum + wave);
    }

    /// <summary>
    /// 判断指定坐标是否落入东南深水海湾（水深 >= 0.9m，NavigationGrid 标为 Blocked 禁行）
    /// </summary>
    public bool IsInDeepWater(float x, float z)
    {
        if (SampleSignedCoastDistance(x, z) <= 10.0f) return false;
        return SampleTerrainHeight(x, z) <= DeepWaterThresholdY;
    }

    /// <summary>
    /// 判断指定坐标是否处于城镇-沙滩过渡带（适合放置沙袋工事、应急帐篷与车辙土路）
    /// </summary>
    public bool IsOnBeachShoreline(float x, float z)
    {
        float d = SampleSignedCoastDistance(x, z);
        return d >= -26.0f && d <= 22.0f && x > 0f && z > 0f;
    }

    private float SampleRawTerrainHeight(float x, float z)
    {
        float flatHalfX = (OuterRingHalfXGrid + 3.6f) * RoadTileSize;
        float flatSouthZ = (SouthRingGridZ + 3.6f) * RoadTileSize;

        // 0. 东南海岸斜坡（~20% 区域）：按平滑正弦海岸线平稳下降至 Y = -12m 海床（严格避开中部核心路网！）
        float coastDist = SampleSignedCoastDistance(x, z);
        if (coastDist > -20f && x > 20f && z > 20f)
        {
            float shoreT = Math.Clamp((coastDist + 20f) / 145f, 0f, 1f);
            float shoreSmooth = shoreT * shoreT * (3f - 2f * shoreT);
            float seabedUndulation = (MathF.Sin(x * 0.045f + _seedPhaseX) * MathF.Cos(z * 0.042f + _seedPhaseZ)) * 0.75f;
            float targetY = -12.0f * shoreSmooth + seabedUndulation * shoreSmooth;
            return MathF.Min(0f, targetY);
        }

        // 1. 城区及东西南郊区平地（一直延伸至北山 2 格纯直道起坡脚 SlopeFootZ）：中心走廊严格保持 Y = 0 平整
        if (z >= SlopeFootZ)
        {
            // 西北/正西侧边缘略微过渡抬升，衔接西北圆润山崖森林
            if (x < -flatHalfX && z < UrbanCenterZ + 60f)
            {
                float westOut = Math.Clamp((-x - flatHalfX) / 88f, 0f, 1f);
                float nwBlend = westOut * westOut * (3f - 2f * westOut);
                float zFade = Math.Clamp((UrbanCenterZ + 60f - z) / 180f, 0f, 1f);
                float terrace = 18.0f + (MathF.Sin(x * 0.025f + _seedPhaseX) * MathF.Cos(z * 0.024f + _seedPhaseZ) * 0.5f + 0.5f) * 14.0f;
                return nwBlend * zFade * terrace;
            }

            if (MathF.Abs(x) <= flatHalfX && z <= flatSouthZ)
                return 0f;

            float outX = MathF.Max(0f, MathF.Abs(x) - flatHalfX);
            float outZ = MathF.Max(0f, z - flatSouthZ);
            float distOut = MathF.Sqrt(outX * outX + outZ * outZ);
            float blend = Math.Clamp(distOut / 56f, 0f, 1f);
            float smooth = blend * blend * (3f - 2f * blend);
            float gentleHill = (MathF.Sin(x * 0.014f + _seedPhaseX) * MathF.Cos(z * 0.014f + _seedPhaseZ) + 1f) * 0.90f;
            return gentleHill * smooth;
        }

        float xn = x / HalfSize;
        float corridorMask = Math.Clamp((MathF.Abs(xn) - 0.52f) / 0.48f, 0f, 1f);
        float corridorSmooth = corridorMask * corridorMask * (3f - 2f * corridorMask);
        float sideRidge = (MathF.Sin(x * 0.018f + _seedPhaseX) * 0.5f + 0.5f) * 6.0f * corridorSmooth;

        // 西北角额外平滑阶梯抬升至 +18m ~ +36m（背山面海主山壁！）
        float nwBoost = 0f;
        if (x < -flatHalfX * 0.65f && z < SlopeFootZ)
        {
            float wx = Math.Clamp((-x - flatHalfX * 0.65f) / MathF.Max(40f, HalfSize * 0.52f), 0f, 1f);
            float wz = Math.Clamp((SlopeFootZ - z) / MathF.Max(40f, HalfSize * 0.58f), 0f, 1f);
            float wSm = wx * wx * (3f - 2f * wx);
            float zSm = wz * wz * (3f - 2f * wz);
            float stepWave = (MathF.Sin(x * 0.022f - z * 0.019f + _seedPhaseX) * 0.5f + 0.5f) * 10.0f;
            nwBoost = wSm * zSm * (18.0f + stepWave);
        }

        // 2. 2 格（40m）均匀缓坡过渡带 [SlopeTopZ, SlopeFootZ]：自然山坡与 7.13° 公路缓坡同频柔和攀升 0m -> 5.0m
        if (z >= SlopeTopZ)
        {
            float t = Math.Clamp((SlopeFootZ - z) / MathF.Max(1f, SlopeFootZ - SlopeTopZ), 0f, 1f);
            float smooth = t * t * (3f - 2f * t);
            return SafeCampPlateauY * smooth + (sideRidge + nwBoost * 0.45f) * smooth;
        }

        // 3. 北山山顶宽阔水平平台 [campNorthFlatZ, SlopeTopZ]
        float campNorthFlatZ = GridToWorld(SafeCampGridZ) - 18.0f;
        if (z >= campNorthFlatZ)
        {
            return SafeCampPlateauY + sideRidge + nwBoost * 0.65f;
        }

        // 4. 远景北部与西北山脉高峰 (z < campNorthFlatZ)：平滑阶梯抬升至 +18m ~ +36m
        float mT = Math.Clamp((campNorthFlatZ - z) / MathF.Max(1f, HalfSize + campNorthFlatZ), 0f, 1f);
        float mBlend = mT * mT * (3f - 2f * mT);

        float valleyDist = MathF.Max(0f, MathF.Abs(xn) - 0.46f) * 1.75f + MathF.Max(0f, mT - 0.25f) * 1.55f;
        float mountainFactor = Math.Clamp(valleyDist, 0f, 1.35f);

        float peakNoise =
            (MathF.Sin(x * 0.018f + _seedPhaseX) * MathF.Cos(z * 0.020f + _seedPhaseZ) * 0.5f + 0.5f) * 20f +
            (MathF.Sin(x * 0.041f - z * 0.035f) * 0.5f + 0.5f) * 9f;

        float total = SafeCampPlateauY + sideRidge * (1f - mBlend * 0.35f) + nwBoost + mT * 6.5f + mBlend * mountainFactor * mountainFactor * (13f + peakNoise);
        return MathF.Min(total, 38.0f);
    }

    /// <summary>
    /// 计算北山及全城正交道路网的精确连续设计高程（单位：米）：
    /// - 城区外环、东西南郊区与起坡脚以南全线水平 y = 0.0m；
    /// - 北山营地水平平台（SafeCampGridZ 及以北）全线水平 y = SafeCampPlateauY (5.0m)；
    /// - 两者之间恰好 2 格（40m）纯直道严格线性匀速爬坡（倾角 7.13°），绝无半山腰横向路口与“平-陡-平”阶梯，接口高程误差 0.000m！
    /// </summary>
    public float SampleDesignRoadBaseY(float x, float z)
    {
        if (z >= SlopeFootZ)
            return 0f;
        if (z <= SlopeTopZ)
            return SafeCampPlateauY;

        float t = Math.Clamp((SlopeFootZ - z) / MathF.Max(0.1f, SlopeFootZ - SlopeTopZ), 0f, 1f);
        return SafeCampPlateauY * t;
    }

    /// <summary>
    /// 统一 3D 高度采样（内置绿草自然缓边坡贴路整平、停机坪平坦台地与郊区/山地建筑局部拍平）
    /// </summary>
    public float SampleTerrainHeight(float x, float z)
    {
        float raw = SampleRawTerrainHeight(x, z);

        // 1. 东北高台岬角停机坪平坦岩石平台（半径 20m 内严格水平 HelipadBaseY = +9.5m，20m~32m 平滑陡岩坡过渡至周边地面，不抬高西侧 40m 处停机坪入口节点）
        float hdx = x - HelipadPoint.X;
        float hdz = z - HelipadPoint.Z;
        float hDist = MathF.Sqrt(hdx * hdx + hdz * hdz);
        if (hDist <= 20.0f)
            return HelipadBaseY;
        if (hDist < 32.0f && raw < HelipadBaseY)
        {
            float t = (hDist - 20.0f) / 12.0f;
            float smooth = t * t * (3f - 2f * t);
            raw = HelipadBaseY + (raw - HelipadBaseY) * smooth;
        }

        // 1.5 东北高台连接坡道土台（起于停机坪入口路缘外侧 x = HelipadPoint.X - 30m，升上 +9.5m 高台，保持入口节点 Y=0）
        float rampStartX = HelipadPoint.X - 30.0f;
        float rampEndX = HelipadPoint.X - 18.0f;
        if (x > rampStartX && x < HelipadPoint.X && MathF.Abs(z - HelipadPlateauZ) < 15.0f)
        {
            float dzRamp = MathF.Abs(z - HelipadPlateauZ);
            float tSlope = Math.Clamp((x - rampStartX) / MathF.Max(1f, rampEndX - rampStartX), 0f, 1f);
            float rampH = HelipadBaseY * tSlope * tSlope * (3f - 2f * tSlope);
            float sideFade = dzRamp <= 7.5f ? 1f : (1f - (dzRamp - 7.5f) / 7.5f);
            sideFade = sideFade * sideFade * (3f - 2f * sideFade);
            raw = MathF.Max(raw, rampH * sideFade);
        }

        // 2. 北部坡带与山顶营地道路绿草自然缓护坡：
        //    道路内缘（半宽 9.2m 严密藏于 10m 人行道下沿之内）轻贴至路面下沿 +0.02m（绝不穿出路面且告别硬切深沟）；
        //    路缘外侧 8.0m 过渡带（落在 5m~10m 缓护坡区间）用 smoothstep 柔顺贴回自然草地！
        if (z < SlopeFootZ + 18f && SafeCampGridZ < NorthRingGridZ)
        {
            float minCorridorDist = float.MaxValue;
            float minZ = GridToWorld(SafeCampGridZ) - RoadTileSize * 0.5f;
            float maxZ = SlopeFootZ + RoadTileSize * 0.5f;
            float westX = GridToWorld(-OuterRingHalfXGrid);
            float eastX = GridToWorld(OuterRingHalfXGrid);

            if (z >= minZ - 18f && z <= maxZ + 18f)
            {
                float clampZ = Math.Clamp(z, minZ, maxZ);
                float dz = z - clampZ;
                float dW = MathF.Sqrt((x - westX) * (x - westX) + dz * dz);
                float dC = MathF.Sqrt(x * x + dz * dz);
                float dE = MathF.Sqrt((x - eastX) * (x - eastX) + dz * dz);
                minCorridorDist = MathF.Min(dW, MathF.Min(dC, dE));
            }

            if (x >= westX - 18f && x <= eastX + 18f)
            {
                float clampX = Math.Clamp(x, westX, eastX);
                float dx = x - clampX;
                float dCamp = MathF.Sqrt(dx * dx + (z - GridToWorld(SafeCampGridZ)) * (z - GridToWorld(SafeCampGridZ)));
                minCorridorDist = MathF.Min(minCorridorDist, dCamp);
            }

            const float flatCorridorHalf = 9.2f; // 严密藏于 10m 路缘下沿之内
            const float grassSlopeWidth = 8.0f;  // 5m~10m 柔和绿草自然护坡过渡带
            if (minCorridorDist < flatCorridorHalf + grassSlopeWidth)
            {
                float roadUnderY = SampleDesignRoadBaseY(x, z) + 0.02f;
                if (minCorridorDist <= flatCorridorHalf)
                {
                    raw = roadUnderY;
                }
                else
                {
                    float t = (minCorridorDist - flatCorridorHalf) / grassSlopeWidth;
                    float smooth = t * t * (3f - 2f * t);
                    raw = roadUnderY + (raw - roadUnderY) * smooth;
                }
            }
        }

        // 3. 郊区/山地民房地块局部拍平
        if (raw > 0.05f && Buildings.Count > 0)
        {
            var bucket = GetBuildingBucket(x, z);
            for (int k = 0; k < bucket.Count; k++)
            {
                var b = Buildings[bucket[k]];
                if (b.Kind is BuildingKind.Skyscraper or BuildingKind.Commercial) continue;

                float dx = MathF.Abs(x - b.CenterX) - b.HalfWidth;
                float dz = MathF.Abs(z - b.CenterZ) - b.HalfDepth;
                if (dx <= 5.0f && dz <= 5.0f)
                {
                    float outside = MathF.Max(0f, MathF.Max(dx, dz));
                    if (outside <= 0.001f)
                        return b.BaseY;
                    float t = outside / 5.0f;
                    float smooth = t * t * (3f - 2f * t);
                    return b.BaseY + (raw - b.BaseY) * smooth;
                }
            }
        }

        return raw;
    }

    private void BuildOrthogonalRoadNetwork(WorldScaleConfig config, int helipadGx, int helipadGz)
    {
        // 记录所有被涂绘为道路的网格及其最高道路等级（Arterial < Collector < Rural < DirtTrack，数值越小等级越高）
        var cellTypes = new Dictionary<(int Gx, int Gz), RoadType>(256);

        void PaintCell(int gx, int gz, RoadType type)
        {
            if (cellTypes.TryGetValue((gx, gz), out var existing))
            {
                if ((byte)type < (byte)existing)
                    cellTypes[(gx, gz)] = type;
            }
            else
            {
                cellTypes[(gx, gz)] = type;
            }
        }

        void PaintLineX(int gz, int gxFrom, int gxTo, RoadType type)
        {
            int a = Math.Min(gxFrom, gxTo);
            int b = Math.Max(gxFrom, gxTo);
            for (int gx = a; gx <= b; gx++) PaintCell(gx, gz, type);
        }

        void PaintLineZ(int gx, int gzFrom, int gzTo, RoadType type)
        {
            int a = Math.Min(gzFrom, gzTo);
            int b = Math.Max(gzFrom, gzTo);
            for (int gz = a; gz <= b; gz++) PaintCell(gx, gz, type);
        }

        int parkRing = ParkHalfExtentGrid + 1; // 2（紧贴 3×3 中央公园外围的矩形环道）
        int parkN = CenterGridZ - parkRing;
        int parkS = CenterGridZ + parkRing;
        int parkW = -parkRing;
        int parkE = parkRing;

        int outerW = -OuterRingHalfXGrid;
        int outerE = OuterRingHalfXGrid;
        int outerN = NorthRingGridZ;
        int outerS = SouthRingGridZ;

        // ============================================================
        // 1. 中央矩形公园广场内环大道（Arterial，围绕 60m×60m 绿地与资料馆）
        // ============================================================
        PaintLineX(parkN, parkW, parkE, RoadType.Arterial);
        PaintLineX(parkS, parkW, parkE, RoadType.Arterial);
        PaintLineZ(parkW, parkN, parkS, RoadType.Arterial);
        PaintLineZ(parkE, parkN, parkS, RoadType.Arterial);

        // ============================================================
        // 2. 矩形外环大道（Arterial 主干道）
        // ============================================================
        PaintLineX(outerN, outerW, outerE, RoadType.Arterial);
        PaintLineX(outerS, outerW, outerE, RoadType.Arterial);
        PaintLineZ(outerW, outerN, outerS, RoadType.Arterial);
        PaintLineZ(outerE, outerN, outerS, RoadType.Arterial);

        // ============================================================
        // 3. 十字主干道（东西 & 南北贯通，优雅避开中央公园内部）
        // ============================================================
        int maxGrid = (int)MathF.Floor((HalfSize - 32f) / RoadTileSize);
        int westExt = Math.Max(-maxGrid, outerW - 3);
        int eastExt = Math.Min(maxGrid, outerE + 3);
        int southExt = Math.Min(maxGrid, outerS + 3);

        // 东西主干道（西郊 -> 公园西缘；公园东缘 -> 东郊）
        PaintLineX(CenterGridZ, westExt, parkW, RoadType.Arterial);
        PaintLineX(CenterGridZ, parkE, eastExt, RoadType.Arterial);

        // 南北主干道（北外环 -> 公园北缘；公园南缘 -> 南城入口）
        PaintLineZ(0, outerN, parkN, RoadType.Arterial);
        PaintLineZ(0, parkS, southExt, RoadType.Arterial);

        // ============================================================
        // 4. 稀疏正交内部支路（大中城市按 4 格 = 80m 步长细分街区，确保街区间距保持 3~4 格 60~80m）
        // ============================================================
        for (int gx = parkE + 4; gx <= outerE - 3; gx += 4)
        {
            PaintLineZ(gx, outerN, outerS, RoadType.Collector);
            PaintLineZ(-gx, outerN, outerS, RoadType.Collector);
        }
        for (int gz = parkS + 4; gz <= outerS - 3; gz += 4)
            PaintLineX(gz, outerW, outerE, RoadType.Collector);
        for (int gz = parkN - 4; gz >= outerN + 3; gz -= 4)
            PaintLineX(gz, outerW, outerE, RoadType.Collector);

        // 郊区东西南简洁正交支路（与主干道构成宽敞郊区田园街区，无斜路无死角）
        int suburbW = Math.Max(-maxGrid, outerW - 3);
        int suburbE = Math.Min(maxGrid, outerE + 3);
        int suburbS = Math.Min(maxGrid, outerS + 3);
        // 西郊南北联络支路（连接西郊十字干道与南外环延伸线）
        PaintLineZ(suburbW, CenterGridZ, outerS, RoadType.Rural);
        PaintLineX(outerS, suburbW, outerW, RoadType.Rural);
        // 南郊东西小支路（连接西外环南延 -> 南城入口 -> 东外环南延）
        PaintLineZ(outerW, outerS, suburbS, RoadType.Rural);
        PaintLineX(suburbS, outerW, 0, RoadType.Rural);

        // ============================================================
        // 5. 笔直向北通往北山安全区的正交通道（左/中/右 3 条平行纯直道爬坡 + 山顶水平营地联络道）
        //    彻底移除坡带内的半山腰横向路口，保证所有丁字/十字/弯道全部落在平地(y=0)或北山山顶平台(y=5.0m)上！
        // ============================================================
        int safeCampGz = SafeCampGridZ;

        // 中轴正北高速（Arterial 笔直上山直抵中央避难营地）
        PaintLineZ(0, safeCampGz, outerN, RoadType.Arterial);
        // 东西两翼笔直北上通道（外环两端直接向北贯通北山营地，坡段纯直道无任何横向路口）
        int westNorthX = outerW;
        int eastNorthX = outerE;
        PaintLineZ(westNorthX, safeCampGz, outerN, RoadType.Collector);
        PaintLineZ(eastNorthX, safeCampGz, outerN, RoadType.Collector);

        // 北山避难高地横向营地联络道（整条坐落于 y = 5.0m 宽阔山顶水平草坪上，连接三大安全区营地）
        PaintLineX(safeCampGz, westNorthX, eastNorthX, RoadType.Collector);

        SafeZoneCamps.Add((GridToWorld(westNorthX), GridToWorld(safeCampGz)));
        SafeZoneCamps.Add((0f, GridToWorld(safeCampGz)));
        SafeZoneCamps.Add((GridToWorld(eastNorthX), GridToWorld(safeCampGz)));

        // ============================================================
        // 6. 东北高台岬角停机坪专用正交支路（从东外环东北侧笔直垂直通向停机坪入口，留出 40m 坡台净空绝不穿模！）
        // ============================================================
        int heliEntryEndGx = Math.Max(outerE + 1, helipadGx - 2); // 距停机坪中心 2 格 = 40m
        PaintLineX(helipadGz, outerE, heliEntryEndGx, RoadType.Collector);
        // 同时保持东郊十字主干道平稳连接（避开东南海岸水湾）
        PaintLineZ(suburbE, CenterGridZ, Math.Min(outerS - 1, CenterGridZ + 2), RoadType.Rural);
        PaintLineX(Math.Min(outerS - 1, CenterGridZ + 2), outerE, suburbE, RoadType.Rural);

        // ============================================================
        // 7. 固定核心地标坐标（严格落在正交矩形街区内，正门面向主干道斑马线！）
        // ============================================================
        LibraryPoint = (CentralParkCenter.X, CentralParkCenter.Z);
        // 6. 建筑生成需额外检查避开东南海湾深水与沙滩
        // 同时让 BuildRectangularBlockBuildings 严格保持在中部平坦台地
        // (原有逻辑已通过 IsNearAnyRoad 与城区外环约束自动满足)
        int landmarkGx = Math.Min(outerE - 2, parkE + 2); // 位于内环与外环之间的宽敞首排街区（小镇 ±4 → ±80m）
        int landmarkGz = CenterGridZ - 1;                 // 紧邻东西主轴北侧首排街区（面向南侧东西主干道）
        int southLandmarkGz = CenterGridZ + 1;            // 紧邻东西主轴南侧首排街区（与医院/超市隔主干道对称）
        HospitalPoint    = (GridToWorld(-landmarkGx), GridToWorld(landmarkGz));
        SupermarketPoint = (GridToWorld(landmarkGx),  GridToWorld(landmarkGz));
        PharmacyPoint    = (GridToWorld(-landmarkGx), GridToWorld(southLandmarkGz));
        WorkshopPoint    = (GridToWorld(landmarkGx),  GridToWorld(southLandmarkGz));

        // ============================================================
        // 8. 生成全部唯一正交路块 OrthogonalRoadTile（计算精确 4-bit 邻接掩码 + 克制斑马线标记）
        // ============================================================
        var masks = new Dictionary<(int Gx, int Gz), byte>(cellTypes.Count);
        foreach (var kv in cellTypes)
        {
            var (gx, gz) = kv.Key;
            byte m = 0;
            if (cellTypes.ContainsKey((gx, gz - 1))) m |= DirNorth;
            if (cellTypes.ContainsKey((gx + 1, gz))) m |= DirEast;
            if (cellTypes.ContainsKey((gx, gz + 1))) m |= DirSouth;
            if (cellTypes.ContainsKey((gx - 1, gz))) m |= DirWest;
            masks[(gx, gz)] = m;
        }

        // 克制斑马线集合：仅允许在主干道十字路口相邻 1 格，或医院/超市/中央资料馆广场正门前 1 格直道出现！
        var crosswalkCells = new HashSet<(int Gx, int Gz)>();
        bool IsStraightCell(int gx, int gz) => masks.TryGetValue((gx, gz), out byte mm) && (mm == (DirNorth | DirSouth) || mm == (DirEast | DirWest));

        // A. 医院、超市与中央广场四门正前方的核心过街斑马线
        (int Gx, int Gz)[] landmarkFrontCandidates =
        {
            (-landmarkGx, CenterGridZ),     // 西区医院正门前
            ( landmarkGx, CenterGridZ),     // 东区超市正门前
            (0, parkS + 1),                 // 中央资料馆广场南门主轴
            (0, parkN - 1),                 // 中央资料馆广场北门主轴
            (parkW - 1, CenterGridZ),       // 中央广场西门主轴
            (parkE + 1, CenterGridZ)        // 中央广场东门主轴
        };
        for (int i = 0; i < landmarkFrontCandidates.Length; i++)
        {
            var c = landmarkFrontCandidates[i];
            if (IsStraightCell(c.Gx, c.Gz))
                crosswalkCells.Add(c);
        }

        // B. 主干道四向十字路口（mask == 15 且 Arterial）相邻直道格克制补充斑马线（严防相邻两格连画斑马线！）
        foreach (var kv in masks)
        {
            if (kv.Value != (DirNorth | DirEast | DirSouth | DirWest)) continue;
            if (cellTypes[kv.Key] != RoadType.Arterial) continue;
            var (gx, gz) = kv.Key;
            (int nx, int nz)[] dirs = { (gx, gz - 1), (gx + 1, gz), (gx, gz + 1), (gx - 1, gz) };
            for (int d = 0; d < dirs.Length; d++)
            {
                var nb = dirs[d];
                if (!IsStraightCell(nb.nx, nb.nz)) continue;
                // 若周围 1 格已有斑马线则跳过，保证视觉克制清爽
                if (crosswalkCells.Contains((nb.nx - 1, nb.nz)) || crosswalkCells.Contains((nb.nx + 1, nb.nz))
                    || crosswalkCells.Contains((nb.nx, nb.nz - 1)) || crosswalkCells.Contains((nb.nx, nb.nz + 1)))
                    continue;
                crosswalkCells.Add(nb);
            }
        }

        foreach (var kv in cellTypes.OrderBy(k => k.Key.Gz).ThenBy(k => k.Key.Gx))
        {
            var (gx, gz) = kv.Key;
            float cx = GridToWorld(gx);
            float cz = GridToWorld(gz);
            bool isUrban = Math.Abs(gx) <= OuterRingHalfXGrid && gz >= NorthRingGridZ && gz <= SouthRingGridZ;
            int idx = RoadTiles.Count;
            _roadTileLookup[(gx, gz)] = idx;
            RoadTiles.Add(new OrthogonalRoadTile(
                gx, gz, cx, cz,
                masks[(gx, gz)],
                kv.Value,
                IsCrosswalk: crosswalkCells.Contains((gx, gz)),
                IsUrbanCore: isUrban));
        }

        // ============================================================
        // 9. 由正交网格精确压缩生成 RoadGraph（所有节点严格位于网格中心，全边 0°/90° 正交！）
        // ============================================================
        var gridToNodeId = new Dictionary<(int Gx, int Gz), int>(128);
        bool IsKeyGraphNode(int gx, int gz)
        {
            byte m = masks[(gx, gz)];
            // 所有非直道格（十字/T字/弯道/尽头）必须是图节点
            if (m != (DirNorth | DirSouth) && m != (DirEast | DirWest))
                return true;
            // 安全区营地坐标或长直道每隔 4 格插一个图节点，保证 BPR 热力图与局部路径精细度
            if (gz == safeCampGz && (gx == westNorthX || gx == 0 || gx == eastNorthX))
                return true;
            if (m == (DirNorth | DirSouth) && Math.Abs(gz) % 4 == 0)
                return true;
            if (m == (DirEast | DirWest) && Math.Abs(gx) % 4 == 0)
                return true;
            return false;
        }

        foreach (var tile in RoadTiles)
        {
            if (!IsKeyGraphNode(tile.GridX, tile.GridZ)) continue;
            bool isSafeExit = tile.GridZ == safeCampGz && (tile.GridX == westNorthX || tile.GridX == 0 || tile.GridX == eastNorthX);
            string label = isSafeExit
                ? $"北山避难营地_{tile.GridX}"
                : (tile.GridX == heliEntryEndGx && tile.GridZ == helipadGz
                    ? "停机坪入口"
                    : (tile.IsUrbanCore ? $"城区路口_{tile.GridX}_{tile.GridZ}" : $"郊区节点_{tile.GridX}_{tile.GridZ}"));
            int nid = Roads.AddNode(label, tile.CenterX, tile.CenterZ, isSafeZoneExit: isSafeExit, isUrbanCore: tile.IsUrbanCore);
            gridToNodeId[(tile.GridX, tile.GridZ)] = nid;
        }

        // 从每个关键图节点沿东(+X)与南(+Z)两个正方向扫描到下一个关键图节点，建立精确正交双向路边（杜绝重复边与斜边！）
        foreach (var kv in gridToNodeId.OrderBy(k => k.Key.Gz).ThenBy(k => k.Key.Gx))
        {
            var (gx, gz) = kv.Key;
            int nodeA = kv.Value;
            byte m = masks[(gx, gz)];

            // 向东 (+X) 追踪
            if ((m & DirEast) != 0)
            {
                RoadType segType = cellTypes[(gx, gz)];
                int cx = gx + 1;
                while (cellTypes.TryGetValue((cx, gz), out var ct))
                {
                    if ((byte)ct > (byte)segType) segType = ct;
                    if (gridToNodeId.TryGetValue((cx, gz), out int nodeB))
                    {
                        Roads.AddBidirectionalRoad(nodeA, nodeB, segType);
                        break;
                    }
                    cx++;
                }
            }

            // 向南 (+Z) 追踪
            if ((m & DirSouth) != 0)
            {
                RoadType segType = cellTypes[(gx, gz)];
                int cz = gz + 1;
                while (cellTypes.TryGetValue((gx, cz), out var ct))
                {
                    if ((byte)ct > (byte)segType) segType = ct;
                    if (gridToNodeId.TryGetValue((gx, cz), out int nodeB))
                    {
                        Roads.AddBidirectionalRoad(nodeA, nodeB, segType);
                        break;
                    }
                    cz++;
                }
            }
        }

        // 收集城区与郊区人行道安全出生点
        for (int i = 0; i < Roads.Edges.Count; i++)
        {
            var e = Roads.Edges[i];
            if (e.Type == RoadType.DirtTrack) continue;
            var na = Roads.Nodes[e.FromNodeId];
            var nb = Roads.Nodes[e.ToNodeId];
            if (na.Z < WildernessStartZ + 8f || nb.Z < WildernessStartZ + 8f) continue;

            var (sx1, sz1, _, _) = Roads.SampleSidewalkPose(e.Id, 0.30f);
            var (sx2, sz2, _, _) = Roads.SampleSidewalkPose(e.Id, 0.70f);
            ResidentialSidewalkSpawns.Add((sx1, sz1));
            ResidentialSidewalkSpawns.Add((sx2, sz2));
        }
    }

    /// <summary>
    /// 按矩形街区网格生成建筑与地标：
    /// - 所有建筑朝向严格锁定为 0° / 90° / 180° / 270° 正面朝向最近街道；
    /// - 建筑外墙距离任何道路外缘严格退让 >= 4.0m，且每个街区保留充裕采光与绿化空地，零穿模零拥挤！
    /// </summary>
    private void BuildRectangularBlockBuildings(WorldScaleConfig config, Random rng)
    {
        int buildingId = 0;
        int maxGrid = (int)MathF.Floor((HalfSize - 36f) / RoadTileSize);
        int northBuildLimitGz = NorthRingGridZ;
        int southBuildLimitGz = Math.Min(maxGrid, SouthRingGridZ + 3);
        int eastBuildLimitGx = Math.Min(maxGrid, OuterRingHalfXGrid + 3);
        int westBuildLimitGx = -eastBuildLimitGx;

        int hospGx = WorldToGrid(HospitalPoint.X);
        int hospGz = WorldToGrid(HospitalPoint.Z);
        int supGx  = WorldToGrid(SupermarketPoint.X);
        int supGz  = WorldToGrid(SupermarketPoint.Z);
        int pharmGx = WorldToGrid(PharmacyPoint.X);
        int pharmGz = WorldToGrid(PharmacyPoint.Z);
        int workGx  = WorldToGrid(WorkshopPoint.X);
        int workGz  = WorldToGrid(WorkshopPoint.Z);

        // 1. 优先安放医院、超市、社区药店与五金工坊四座地标商业楼（碰撞箱严格对齐 GLB 真实外墙！）
        void PlaceLandmarkBuilding(int gx, int gz, bool isHospital, bool isSupermarket, bool isPharmacy = false, bool isWorkshop = false)
        {
            float bx = GridToWorld(gx);
            float bz = GridToWorld(gz);
            if (_roadTileLookup.ContainsKey((gx, gz))) return;
            float baseY = SampleRawTerrainHeight(bx, bz);
            int variant = isHospital ? 0 : (isSupermarket ? 1 : (isPharmacy ? 2 : 3));
            float rotY = (isPharmacy || isWorkshop) ? MathF.PI : 0f; // 北侧楼朝南(+Z)，南侧楼朝北(-Z)对望东西主干道
            var (scale, halfW, halfD) = ComputeRealBuildingBounds(BuildingKind.Commercial, variant, 11.2f, rotY, maxHalfExtent: 5.8f);
            Buildings.Add(new BuildingFootprint(
                Id: buildingId++,
                Kind: BuildingKind.Commercial,
                VariantIndex: variant,
                CenterX: bx,
                CenterZ: bz,
                BaseY: baseY,
                HalfWidth: halfW,
                HalfDepth: halfD,
                Scale: scale,
                RotationY: rotY,
                IsSupermarket: isSupermarket,
                IsHospital: isHospital,
                IsPharmacy: isPharmacy,
                IsWorkshop: isWorkshop));
        }

        PlaceLandmarkBuilding(hospGx, hospGz, isHospital: true, isSupermarket: false);
        PlaceLandmarkBuilding(supGx, supGz, isHospital: false, isSupermarket: true);
        // 若西南/东南首排格因海湾靠近水面或已成路，自动沿同排向内回退找安全陆地格
        if (_roadTileLookup.ContainsKey((pharmGx, pharmGz)) || SampleSignedCoastDistance(PharmacyPoint.X, PharmacyPoint.Z) > -14f)
        {
            pharmGx = Math.Max(-OuterRingHalfXGrid + 1, pharmGx + 1);
            PharmacyPoint = (GridToWorld(pharmGx), GridToWorld(pharmGz));
        }
        if (_roadTileLookup.ContainsKey((workGx, workGz)) || SampleSignedCoastDistance(WorkshopPoint.X, WorkshopPoint.Z) > -14f)
        {
            workGx = Math.Min(OuterRingHalfXGrid - 1, workGx - 1);
            WorkshopPoint = (GridToWorld(workGx), GridToWorld(workGz));
        }
        PlaceLandmarkBuilding(pharmGx, pharmGz, isHospital: false, isSupermarket: false, isPharmacy: true);
        PlaceLandmarkBuilding(workGx, workGz, isHospital: false, isSupermarket: false, isWorkshop: true);

        // 2. 遍历正交网格街区：在所有合法非道路临街格中规律排布建筑，保留适当街区口袋公园与呼吸感
        for (int gz = northBuildLimitGz; gz <= southBuildLimitGz; gz++)
        {
            for (int gx = westBuildLimitGx; gx <= eastBuildLimitGx; gx++)
            {
                if (_roadTileLookup.ContainsKey((gx, gz))) continue;
                if ((gx == hospGx && gz == hospGz) || (gx == supGx && gz == supGz)
                    || (gx == pharmGx && gz == pharmGz) || (gx == workGx && gz == workGz)) continue;

                // 绝不盖进中央 3×3 矩形公园广场（留给抗灾资料馆与大片公园绿地）
                if (Math.Abs(gx) <= ParkHalfExtentGrid && Math.Abs(gz - CenterGridZ) <= ParkHalfExtentGrid)
                    continue;

                float bx = GridToWorld(gx);
                float bz = GridToWorld(gz);
                if (bz < WildernessStartZ + 12f) continue;

                // 严格避开城郊固定停机坪周围 28m 净空区
                float hpDx = bx - HelipadPoint.X;
                float hpDz = bz - HelipadPoint.Z;
                if (hpDx * hpDx + hpDz * hpDz < 28f * 28f) continue;

                // 查找最近的正交邻街方向，锁定建筑朝向为 0°/90°/180°/270°（无临街道路的街区最腹地留作绿地！）
                bool roadS = _roadTileLookup.ContainsKey((gx, gz + 1));
                bool roadN = _roadTileLookup.ContainsKey((gx, gz - 1));
                bool roadE = _roadTileLookup.ContainsKey((gx + 1, gz));
                bool roadW = _roadTileLookup.ContainsKey((gx - 1, gz));

                float rotY;
                if (roadS) rotY = 0f;                   // 正面朝南 (+Z)
                else if (roadN) rotY = MathF.PI;        // 正面朝北 (-Z)
                else if (roadE) rotY = MathF.PI * 0.5f; // 正面朝东 (+X)
                else if (roadW) rotY = -MathF.PI * 0.5f;// 正面朝西 (-X)
                else continue;                          // 非临街的街区中心格保留为开阔草坪/口袋公园，杜绝过度拥挤！

                bool isUrban = Math.Abs(gx) <= OuterRingHalfXGrid && gz >= NorthRingGridZ && gz <= SouthRingGridZ;

                // 适度留白：城区留出 ~28% 街角/口袋绿地，郊区留出 ~45% 田园庭院空隙，画面呼吸感极佳
                double skipChance = isUrban ? 0.28 : 0.45;
                if (rng.NextDouble() < skipChance) continue;

                BuildingKind kind;
                float scale;
                float halfW;
                float halfD;
                int variant;

                if (isUrban)
                {
                    bool nearCenter = Math.Abs(gx) <= ParkHalfExtentGrid + 3 && Math.Abs(gz - CenterGridZ) <= ParkHalfExtentGrid + 3;
                    bool skyscraper = nearCenter && rng.NextDouble() < 0.45;
                    kind = skyscraper ? BuildingKind.Skyscraper : BuildingKind.Commercial;
                    if (skyscraper)
                    {
                        float rawScale = 8.4f + (float)rng.NextDouble() * 1.4f;
                        variant = rng.Next(0, 5);
                        (scale, halfW, halfD) = ComputeRealBuildingBounds(kind, variant, rawScale, rotY, maxHalfExtent: 5.9f);
                    }
                    else
                    {
                        float rawScale = 10.2f + (float)rng.NextDouble() * 1.6f;
                        variant = rng.Next(0, 8);
                        (scale, halfW, halfD) = ComputeRealBuildingBounds(kind, variant, rawScale, rotY, maxHalfExtent: 5.8f);
                    }
                }
                else
                {
                    kind = BuildingKind.SuburbanHouse;
                    float rawScale = 7.6f + (float)rng.NextDouble() * 1.4f;
                    variant = rng.Next(0, 8);
                    (scale, halfW, halfD) = ComputeRealBuildingBounds(kind, variant, rawScale, rotY, maxHalfExtent: 5.6f);
                }

                // 严格校验：避开东南海湾与沙滩，与全部邻近道路边缘退让 >= 4.0m，无建筑重叠
                if (SampleSignedCoastDistance(bx, bz) > -18f)
                    continue;
                if (IsNearAnyRoad(bx, bz, extraPadding: MathF.Max(halfW, halfD) + 4.0f))
                    continue;
                if (IsInsideAnyBuilding(bx, bz, padding: MathF.Max(halfW, halfD) + 2.5f))
                    continue;

                float baseY = SampleRawTerrainHeight(bx, bz);
                Buildings.Add(new BuildingFootprint(
                    Id: buildingId++,
                    Kind: kind,
                    VariantIndex: variant,
                    CenterX: bx,
                    CenterZ: bz,
                    BaseY: baseY,
                    HalfWidth: halfW,
                    HalfDepth: halfD,
                    Scale: scale,
                    RotationY: rotY,
                    IsSupermarket: false,
                    IsHospital: false));
            }
        }

        // 3. 在北山避难高地营地旁布置少量避难应急站（朝南 0° 正交放置，严查不占路）
        for (int i = 0; i < SafeZoneCamps.Count; i++)
        {
            var camp = SafeZoneCamps[i];
            float sx = camp.X + RoadTileSize;
            float sz = camp.Z - RoadTileSize;
            if (MathF.Abs(sx) < HalfSize * 0.88f && sz > -HalfSize * 0.90f
                && !IsNearAnyRoad(sx, sz, extraPadding: 9.5f)
                && !IsInsideAnyBuilding(sx, sz, padding: 9f))
            {
                float baseY = SampleRawTerrainHeight(sx, sz);
                var (shScale, shHalfW, shHalfD) = ComputeRealBuildingBounds(BuildingKind.MountainShelter, i % 4, 8.2f, 0f, maxHalfExtent: 5.6f);
                Buildings.Add(new BuildingFootprint(
                    Id: buildingId++,
                    Kind: BuildingKind.MountainShelter,
                    VariantIndex: i % 4,
                    CenterX: sx,
                    CenterZ: sz,
                    BaseY: baseY,
                    HalfWidth: shHalfW,
                    HalfDepth: shHalfD,
                    Scale: shScale,
                    RotationY: 0f,
                    IsSupermarket: false,
                    IsHospital: false));
            }
        }
    }

    private void BuildTrees(WorldScaleConfig config, Random rng)
    {
        // 1. 中央矩形公园广场内林木环绕（中央留出 14.5m 半径给城市抗灾资料馆广场，边界以内 27m 整齐绿化）
        float parkBound = (ParkHalfExtentGrid + 0.5f) * RoadTileSize - 3.5f; // 26.5m
        for (int i = 0; i < 28; i++)
        {
            float tx = CentralParkCenter.X + (float)(rng.NextDouble() * 2 - 1) * parkBound;
            float tz = CentralParkCenter.Z + (float)(rng.NextDouble() * 2 - 1) * parkBound;
            float dLib = MathF.Sqrt((tx - LibraryPoint.X) * (tx - LibraryPoint.X) + (tz - LibraryPoint.Z) * (tz - LibraryPoint.Z));
            if (dLib < 14.8f) continue;
            Trees.Add(new TreePlacement(tx, SampleTerrainHeight(tx, tz), tz, 10.5f + (float)rng.NextDouble() * 4.5f, (float)(rng.NextDouble() * Math.PI * 2), rng.NextDouble() < 0.65));
        }

        // 2. 城区街区口袋绿地树木（在街区空地/建筑间隙点缀树荫，绝不占道不穿墙）
        int urbanTreeQuota = config.Preset == WorldPreset.LargeMetropolis ? 90 : (config.Preset == WorldPreset.SmallTown ? 32 : 55);
        for (int i = 0; i < urbanTreeQuota * 4 && Trees.Count < 28 + urbanTreeQuota; i++)
        {
            float tx = (float)(rng.NextDouble() * 2 - 1) * BeltwayRadiusX;
            float tz = GridToWorld(NorthRingGridZ) + (float)rng.NextDouble() * (GridToWorld(SouthRingGridZ) - GridToWorld(NorthRingGridZ));
            if (ClassifyZone(tx, tz) != ZoneType.UrbanCore) continue;
            if (IsNearAnyRoad(tx, tz, extraPadding: 3.5f)) continue;
            if (IsInsideAnyBuilding(tx, tz, padding: 3.5f)) continue;
            Trees.Add(new TreePlacement(tx, SampleTerrainHeight(tx, tz), tz, 9.5f + (float)rng.NextDouble() * 4.0f, (float)(rng.NextDouble() * Math.PI * 2), rng.NextDouble() < 0.50));
        }

        // 3. 西北/正北高密度噪声团簇森林（严禁均匀网格种树，形成参考图左上角立体簇状林海）
        int wildTreeTarget = config.Preset == WorldPreset.LargeMetropolis ? 480 : (config.Preset == WorldPreset.SmallTown ? 240 : 340);
        int clusterCenters = 11;
        var clusters = new (float X, float Z, float R)[clusterCenters];
        for (int c = 0; c < clusterCenters; c++)
        {
            float cx = c < 6
                ? (-HalfSize * 0.90f + (float)rng.NextDouble() * HalfSize * 0.72f) // 重点加密西北山壁
                : ((float)(rng.NextDouble() * 2 - 1) * HalfSize * 0.88f);
            float cz = -HalfSize * 0.92f + (float)rng.NextDouble() * (HalfSize * 0.92f + WildernessStartZ + 55f);
            clusters[c] = (cx, cz, 26f + (float)rng.NextDouble() * 34f);
        }

        int targetTotal = Trees.Count + wildTreeTarget;
        for (int i = 0; i < wildTreeTarget * 6 && Trees.Count < targetTotal; i++)
        {
            var cl = clusters[rng.Next(clusterCenters)];
            float ang = (float)(rng.NextDouble() * Math.PI * 2);
            float rad = MathF.Sqrt((float)rng.NextDouble()) * cl.R;
            float tx = cl.X + MathF.Cos(ang) * rad;
            float tz = cl.Z + MathF.Sin(ang) * rad;
            if (MathF.Abs(tx) > HalfSize * 0.94f || MathF.Abs(tz) > HalfSize * 0.94f) continue;

            if (IsNearAnyRoad(tx, tz, extraPadding: 5.5f)) continue;
            if (IsInsideAnyBuilding(tx, tz, padding: 4.5f)) continue;
            if ((tx - HelipadPoint.X) * (tx - HelipadPoint.X) + (tz - HelipadPoint.Z) * (tz - HelipadPoint.Z) < 34f * 34f) continue;
            if ((tx - RadarStationPoint.X) * (tx - RadarStationPoint.X) + (tz - RadarStationPoint.Z) * (tz - RadarStationPoint.Z) < 16f * 16f) continue;
            if (SampleSignedCoastDistance(tx, tz) > -18f) continue;

            float ty = SampleTerrainHeight(tx, tz);
            if (ty < 0.0f) continue;
            Trees.Add(new TreePlacement(tx, ty, tz, 9.5f + (float)rng.NextDouble() * 7.5f, (float)(rng.NextDouble() * Math.PI * 2), rng.NextDouble() < 0.72));
        }

        // 4. 郊区乡村田野林带（避开东南沙滩与海湾）
        for (int i = 0; i < 160; i++)
        {
            float tx = (float)(rng.NextDouble() * 2 - 1) * HalfSize * 0.92f;
            float tz = WildernessStartZ + (float)rng.NextDouble() * (HalfSize * 0.90f - WildernessStartZ);
            if (ClassifyZone(tx, tz) != ZoneType.SuburbanRural) continue;
            if (SampleSignedCoastDistance(tx, tz) > -26f) continue;
            if (IsNearAnyRoad(tx, tz, extraPadding: 4.5f)) continue;
            if (IsInsideAnyBuilding(tx, tz, padding: 4.5f)) continue;
            if ((tx - HelipadPoint.X) * (tx - HelipadPoint.X) + (tz - HelipadPoint.Z) * (tz - HelipadPoint.Z) < 34f * 34f) continue;

            float ty = SampleTerrainHeight(tx, tz);
            if (ty < -0.1f) continue;
            Trees.Add(new TreePlacement(tx, ty, tz, 9.0f + (float)rng.NextDouble() * 5.2f, (float)(rng.NextDouble() * Math.PI * 2), rng.NextDouble() < 0.55));
        }
        // 4.5 选定东南海湾前沿观潮雷达哨可达安全坐标（已在 IndexBuildingsIntoBuckets 后调用）
    }

    private void SelectSafeRadarStationPoint()
    {
        float bestX = BeltwayRadiusX - 8f;
        float bestZ = UrbanCenterZ + 44f;
        float bestScore = float.MaxValue;
        float bound = HalfSize * 0.88f;

        for (float wz = UrbanCenterZ + 20f; wz <= bound; wz += 8f)
        {
            for (float wx = 12f; wx <= bound; wx += 8f)
            {
                float cd = SampleSignedCoastDistance(wx, wz);
                // 严格落在岸线陆地内侧 6m~18m 平坦观潮带，绝不落水或上陡崖
                if (cd < -20f || cd > -6f) continue;
                if (MathF.Abs(SampleRawTerrainHeight(wx, wz)) > 2.2f) continue;
                if (IsNearAnyRoad(wx, wz, extraPadding: 5.5f)) continue;
                if (IsInsideAnyBuilding(wx, wz, padding: 6.5f)) continue;
                float hpDx = wx - HelipadPoint.X;
                float hpDz = wz - HelipadPoint.Z;
                if (hpDx * hpDx + hpDz * hpDz < 34f * 34f) continue;
                float score = MathF.Abs(cd + 11f) + MathF.Abs(wx - (BeltwayRadiusX + 18f)) * 0.25f;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestX = wx;
                    bestZ = wz;
                }
            }
        }

        // 若某小地图极狭无海岸带，回退至城区东南侧平地并退让出建筑
        if (IsInDeepWater(bestX, bestZ) || IsInsideAnyBuilding(bestX, bestZ, padding: 3.0f))
        {
            var (fx, fz) = PushOutOfBuildings(BeltwayRadiusX - 10f, UrbanCenterZ + 44f, radius: 5.0f);
            bestX = Math.Clamp(fx, 10f, bound);
            bestZ = Math.Clamp(fz, UrbanCenterZ + 20f, bound);
        }
        RadarStationPoint = (bestX, bestZ);
    }

    private void IndexBuildingsIntoBuckets()
    {
        float cell = MapSize / BuildingGridRes;
        for (int i = 0; i < Buildings.Count; i++)
        {
            var b = Buildings[i];
            float pad = 6.5f;
            int minX = Math.Clamp((int)((b.CenterX - b.HalfWidth - pad + HalfSize) / cell), 0, BuildingGridRes - 1);
            int maxX = Math.Clamp((int)((b.CenterX + b.HalfWidth + pad + HalfSize) / cell), 0, BuildingGridRes - 1);
            int minZ = Math.Clamp((int)((b.CenterZ - b.HalfDepth - pad + HalfSize) / cell), 0, BuildingGridRes - 1);
            int maxZ = Math.Clamp((int)((b.CenterZ + b.HalfDepth + pad + HalfSize) / cell), 0, BuildingGridRes - 1);

            for (int gz = minZ; gz <= maxZ; gz++)
                for (int gx = minX; gx <= maxX; gx++)
                    _buildingBuckets[gz * BuildingGridRes + gx].Add(i);
        }
    }

    private List<int> GetBuildingBucket(float x, float z)
    {
        float cell = MapSize / BuildingGridRes;
        int gx = Math.Clamp((int)((x + HalfSize) / cell), 0, BuildingGridRes - 1);
        int gz = Math.Clamp((int)((z + HalfSize) / cell), 0, BuildingGridRes - 1);
        return _buildingBuckets[gz * BuildingGridRes + gx];
    }

    /// <summary>
    /// 基于实测 Kenney .glb 局部半宽/半深比例计算真实世界碰撞箱并按 RotationY 互换宽深；
    /// 过宽型号（如 building-e、building-type-b/d）等比收尺至 maxHalfExtent 内，杜绝视觉墙越界压人行道或造成“假穿墙/假撞墙”。
    /// </summary>
    public static (float Scale, float HalfWidth, float HalfDepth) ComputeRealBuildingBounds(
        BuildingKind kind,
        int variant,
        float desiredScale,
        float rotationY,
        float maxHalfExtent = 5.8f)
    {
        (float rawHx, float rawHz) = kind switch
        {
            BuildingKind.Skyscraper => (variant % 5) switch
            {
                0 => (0.68f, 0.68f),
                1 => (0.68f, 0.68f),
                2 => (0.64f, 0.69f),
                3 => (0.64f, 0.69f),
                _ => (0.65f, 0.62f)
            },
            BuildingKind.Commercial => (variant % 8) switch
            {
                0 => (0.44f, 0.47f), // building-a
                1 => (0.49f, 0.47f), // building-b (超市)
                2 => (0.44f, 0.55f), // building-c
                3 => (0.42f, 0.45f), // building-d
                4 => (0.82f, 0.50f), // building-e（实测宽 1.64，不收尺会越界 3.8m）
                5 => (0.42f, 0.52f), // building-f
                6 => (0.49f, 0.46f), // building-g
                _ => (0.44f, 0.50f)  // building-h
            },
            _ => (variant % 8) switch // SuburbanHouse / MountainShelter
            {
                0 => (0.65f, 0.51f),
                1 => (0.91f, 0.57f),
                2 => (0.64f, 0.51f),
                3 => (0.88f, 0.51f),
                4 => (0.65f, 0.51f),
                5 => (0.71f, 0.70f),
                6 => (0.73f, 0.59f),
                _ => (0.65f, 0.46f)
            }
        };

        float rawMax = MathF.Max(rawHx, rawHz);
        float scale = rawMax * desiredScale > maxHalfExtent ? maxHalfExtent / rawMax : desiredScale;
        float hw = rawHx * scale;
        float hd = rawHz * scale;

        if (MathF.Abs(MathF.Sin(rotationY)) > 0.5f)
            (hw, hd) = (hd, hw);

        // 留出 0.15m 屋檐余量防止人物肩部贴擦 3D 外墙
        return (scale, hw + 0.15f, hd + 0.15f);
    }

    public bool IsInsideAnyBuilding(float x, float z, float padding = 0f)
    {
        // 与 PushOutOfBuildings 保持一致，纳入中央资料馆主大厅与立柱 AABB
        if (MathF.Abs(x - LibraryPoint.X) <= 6.6f + padding &&
            MathF.Abs(z - LibraryPoint.Z) <= 6.5f + padding)
            return true;

        for (int i = 0; i < Buildings.Count; i++)
        {
            var b = Buildings[i];
            if (MathF.Abs(x - b.CenterX) <= b.HalfWidth + padding &&
                MathF.Abs(z - b.CenterZ) <= b.HalfDepth + padding)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 检测 2D 直线段是否穿过任意建筑碰撞体（用于防止 NPC 朝墙另一侧直线硬顶鬼畜）
    /// </summary>
    public bool IsSegmentBlockedByBuilding(float x1, float z1, float x2, float z2, float padding = 0.5f)
    {
        float dx = x2 - x1;
        float dz = z2 - z1;
        float dist = MathF.Sqrt(dx * dx + dz * dz);
        if (dist < 1.0f) return false;
        int steps = Math.Clamp((int)MathF.Ceiling(dist / 2.0f), 2, 48);
        for (int i = 1; i < steps; i++)
        {
            float t = i / (float)steps;
            float px = x1 + dx * t;
            float pz = z1 + dz * t;
            if (IsInsideAnyBuilding(px, pz, padding))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 为位于建筑底座内的地标 POI（如超市、医院、资料馆）计算外部人行道入口坐标与外法向。
    /// 优先朝向正南主干道（+Z），至少在建筑 AABB 外侧留出 minClearance 缓冲，避免把建筑正中心作为步行终点。
    /// </summary>
    public (float X, float Z, float OutDirX, float OutDirZ) ComputeBuildingSidewalkEntry(
        float centerX,
        float centerZ,
        float minClearance = 3.2f)
    {
        float bCx, bCz, bHw, bHd;
        bool found = false;

        if (MathF.Abs(centerX - LibraryPoint.X) <= 6.6f + 1.5f &&
            MathF.Abs(centerZ - LibraryPoint.Z) <= 6.5f + 1.5f)
        {
            bCx = LibraryPoint.X;
            bCz = LibraryPoint.Z;
            bHw = 6.6f;
            bHd = 6.5f;
            found = true;
        }
        else
        {
            bCx = centerX; bCz = centerZ; bHw = 0f; bHd = 0f;
            var bucket = GetBuildingBucket(centerX, centerZ);
            for (int k = 0; k < bucket.Count; k++)
            {
                var b = Buildings[bucket[k]];
                if (MathF.Abs(centerX - b.CenterX) <= b.HalfWidth + 1.5f &&
                    MathF.Abs(centerZ - b.CenterZ) <= b.HalfDepth + 1.5f)
                {
                    bCx = b.CenterX;
                    bCz = b.CenterZ;
                    bHw = b.HalfWidth;
                    bHd = b.HalfDepth;
                    found = true;
                    break;
                }
            }
        }

        if (!found)
            return (centerX, centerZ, 0f, 1f);

        float clr = MathF.Max(2.5f, minClearance);
        // 超市、医院与资料馆正门均朝向南侧主干道（+Z），其次东/西/北择优选取最开阔的门前空地
        (float cx, float cz, float ox, float oz)[] candidates =
        {
            (bCx, bCz + bHd + clr, 0f, 1f),
            (bCx + bHw + clr, bCz, 1f, 0f),
            (bCx - bHw - clr, bCz, -1f, 0f),
            (bCx, bCz - bHd - clr, 0f, -1f)
        };

        float bound = HalfSize * 0.94f;
        for (int i = 0; i < candidates.Length; i++)
        {
            var c = candidates[i];
            if (MathF.Abs(c.cx) > bound || MathF.Abs(c.cz) > bound) continue;
            if (!IsInsideAnyBuilding(c.cx, c.cz, padding: 2.0f) && !IsInDeepWater(c.cx, c.cz))
                return c;
        }

        // 兜底：若四面紧凑，沿正南方向推至建筑缓冲外
        var (fx, fz) = PushOutOfBuildings(candidates[0].cx, candidates[0].cz, radius: 2.6f);
        return (fx, fz, 0f, 1f);
    }

    public (float x, float z) PushOutOfBuildings(float x, float z, float radius = 0.8f)
    {
        // 资料馆主大厅与正面四立柱物理碰撞退让（11.6m×9.6m 主厅 + 前柱至 z+5.65m），彻底杜绝 NPC 穿进白墙圆顶建筑
        {
            float lhw = 6.6f + radius;
            float lhd = 6.5f + radius;
            float ldx = x - LibraryPoint.X;
            float ldz = z - LibraryPoint.Z;
            if (MathF.Abs(ldx) < lhw && MathF.Abs(ldz) < lhd)
            {
                float penX = lhw - MathF.Abs(ldx);
                float penZ = lhd - MathF.Abs(ldz);
                if (penX < penZ)
                    x = LibraryPoint.X + (ldx >= 0f ? lhw : -lhw);
                else
                    z = LibraryPoint.Z + (ldz >= 0f ? lhd : -lhd);
            }
        }

        var bucket = GetBuildingBucket(x, z);
        for (int k = 0; k < bucket.Count; k++)
        {
            var b = Buildings[bucket[k]];
            float hw = b.HalfWidth + radius;
            float hd = b.HalfDepth + radius;
            float dx = x - b.CenterX;
            float dz = z - b.CenterZ;

            if (MathF.Abs(dx) < hw && MathF.Abs(dz) < hd)
            {
                float penX = hw - MathF.Abs(dx);
                float penZ = hd - MathF.Abs(dz);
                if (penX < penZ)
                    x = b.CenterX + (dx >= 0f ? hw : -hw);
                else
                    z = b.CenterZ + (dz >= 0f ? hd : -hd);
            }
        }
        return (x, z);
    }

    /// <summary>
    /// 精确检查某点是否侵入任何正交道路格网（或 RoadGraph 边）的保护范围，用于建筑退让 >= 4m 与树木避障
    /// </summary>
    public bool IsNearAnyRoad(float x, float z, float extraPadding = 0f)
    {
        float halfTile = RoadTileSize * 0.5f + extraPadding;
        for (int i = 0; i < RoadTiles.Count; i++)
        {
            var t = RoadTiles[i];
            if (MathF.Abs(x - t.CenterX) < halfTile && MathF.Abs(z - t.CenterZ) < halfTile)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 为自建防空洞/地堡寻找最近的「郊区空旷合法选址」：
    /// 1) 必须位于郊区或旷野开阔地（严禁落在城市核心区 UrbanCore、中央公园 CentralPark 或道路上）；
    /// 2) 距离所有道路外缘严格退让 >= 6.0m（距路格中心 >= 16.0m），100% 不占道不压马路；
    /// 3) 距离所有建筑外墙严格退让 >= 6.0m，且距离停机坪 >= 28.0m、距离其他运营中地堡 >= 28.0m。
    /// </summary>
    public (float X, float Z) FindNearestSuburbanOpenBunkerSite(
        float nearX,
        float nearZ,
        IReadOnlyList<BuiltShelter>? existingShelters = null)
    {
        float bound = HalfSize - 24f;
        const float roadClearance = 6.0f;
        const float bldgClearance = 6.0f;
        const float helipadMinDistSq = 28f * 28f;
        const float otherShelterMinDistSq = 28f * 28f;

        bool IsValidSite(float cx, float cz, bool allowMountainFallback)
        {
            if (cx < -bound || cx > bound || cz < -bound || cz > bound) return false;
            var zone = ClassifyZone(cx, cz);
            if (zone is ZoneType.UrbanCore or ZoneType.CentralPark) return false;
            if (!allowMountainFallback && zone == ZoneType.MountainSafeZone) return false;
            // 避开北山陡峭雪峰区，确保建在平坦/缓坡郊野草地
            if (SampleTerrainHeight(cx, cz) > SafeCampPlateauY + 1.5f) return false;
            if (IsNearAnyRoad(cx, cz, roadClearance)) return false;
            if (IsInsideAnyBuilding(cx, cz, bldgClearance)) return false;

            float hdx = cx - HelipadPoint.X;
            float hdz = cz - HelipadPoint.Z;
            if (hdx * hdx + hdz * hdz < helipadMinDistSq) return false;

            if (existingShelters != null)
            {
                for (int i = 0; i < existingShelters.Count; i++)
                {
                    var sh = existingShelters[i];
                    if (!sh.IsOperational) continue;
                    float sdx = cx - sh.X;
                    float sdz = cz - sh.Z;
                    if (sdx * sdx + sdz * sdz < otherShelterMinDistSq) return false;
                }
            }
            return true;
        }

        // 若当前位置本身已处于郊区/旷野开阔空地，直接就地开工
        if (IsValidSite(nearX, nearZ, allowMountainFallback: false))
            return (nearX, nearZ);

        // 在全图郊区/旷野网格上全局检索距离建造者最近的合规开阔空地（步长 14m，兼顾精度与速度）
        bool found = false;
        float bestX = nearX, bestZ = nearZ;
        float bestDistSq = float.MaxValue;

        for (int pass = 0; pass < 2 && !found; pass++)
        {
            bool allowMountain = pass == 1;
            for (float cz = -bound; cz <= bound; cz += 14f)
            {
                for (float cx = -bound; cx <= bound; cx += 14f)
                {
                    if (!IsValidSite(cx, cz, allowMountain)) continue;
                    float dx = cx - nearX;
                    float dz = cz - nearZ;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        bestX = cx;
                        bestZ = cz;
                        found = true;
                    }
                }
            }
        }

        return found ? (bestX, bestZ) : PushOutOfBuildings(Math.Clamp(nearX, -bound, bound), Math.Clamp(nearZ, -bound, bound), 6.0f);
    }

    public static float PointToSegmentDistSq(float px, float pz, float ax, float az, float bx, float bz)
    {
        float abx = bx - ax;
        float abz = bz - az;
        float abLenSq = abx * abx + abz * abz;
        if (abLenSq < 0.0001f)
            return (px - ax) * (px - ax) + (pz - az) * (pz - az);

        float t = Math.Clamp(((px - ax) * abx + (pz - az) * abz) / abLenSq, 0f, 1f);
        float cx = ax + abx * t;
        float cz = az + abz * t;
        float dx = px - cx;
        float dz = pz - cz;
        return dx * dx + dz * dz;
    }
}
