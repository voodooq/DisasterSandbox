using Core.Simulation.Config;
using Core.Simulation.Traffic;

namespace Core.Simulation.World;

/// <summary>
/// 地理功能分区，由南向北及由内向外自然过渡：中心公园 -> 城市核心 CBD -> 郊区乡村 -> 旷野丘陵 -> 北部山脉与避难高地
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
/// 单栋建筑的统一空间占位记录（驱动核心寻路避障、NPC 住宅/目标点与 3D 表现层严格对齐）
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
    bool IsHospital
);

/// <summary>
/// 树木点位（中心公园、行道树、乡村林带、旷野与北山松林）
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
/// 有机真实城市空间规划单一数据源（Single Source of Truth）：
/// - 核心 CBD：中央环岛公园广场 + 四向放射主干道 + 规整商业街区
/// - 环城外环：16 段平滑椭圆弯曲外环大道
/// - 郊区乡村：向东/西/南延伸的蜿蜒乡间公路与沿弯道朝向分布的独栋民居
/// - 北部旷野与山脉：弯曲出城高速咽喉动脉 + 弧形联络道 + S 形蜿蜒盘山公路直通北山避难高地
/// </summary>
public sealed class CityLayout
{
    public float MapSize { get; }
    public float HalfSize { get; }
    public float SafeZoneZ { get; }
    public float WildernessStartZ { get; }
    public float UrbanCenterZ { get; }
    public float BeltwayRadiusX { get; }
    public float BeltwayRadiusZ { get; }
    public float RoundaboutRadius { get; }

    public RoadGraph Roads { get; }
    public List<BuildingFootprint> Buildings { get; } = new();
    public List<TreePlacement> Trees { get; } = new();

    public (float X, float Z) CentralParkCenter { get; private set; }
    public (float X, float Z) LibraryPoint { get; private set; }
    public (float X, float Z) SupermarketPoint { get; private set; }
    public (float X, float Z) HospitalPoint { get; private set; }
    public List<(float X, float Z)> SafeZoneCamps { get; } = new();
    public List<(float X, float Z)> ResidentialSidewalkSpawns { get; } = new();

    private readonly float _seedPhaseX;
    private readonly float _seedPhaseZ;
    private const int BuildingGridRes = 32;
    private readonly List<int>[] _buildingBuckets = new List<int>[BuildingGridRes * BuildingGridRes];

    private CityLayout(WorldScaleConfig config)
    {
        MapSize = config.MapSizeMeters;
        HalfSize = MapSize * 0.5f;
        UrbanCenterZ = HalfSize * 0.16f;
        RoundaboutRadius = Math.Clamp(MapSize * 0.055f, 38f, 62f);
        BeltwayRadiusX = HalfSize * 0.54f;
        BeltwayRadiusZ = HalfSize * 0.42f;
        WildernessStartZ = UrbanCenterZ - BeltwayRadiusZ - 16f;
        SafeZoneZ = -HalfSize * 0.64f;
        CentralParkCenter = (0f, UrbanCenterZ);

        var rng = new Random(config.Seed ^ 0x3C6EF372);
        _seedPhaseX = (float)rng.NextDouble() * 100f;
        _seedPhaseZ = (float)rng.NextDouble() * 100f;

        for (int i = 0; i < _buildingBuckets.Length; i++)
            _buildingBuckets[i] = new List<int>(4);

        Roads = new RoadGraph();
        BuildOrganicRoadNetwork(config);
        BuildUrbanAndRuralBuildings(config, rng);
        IndexBuildingsIntoBuckets();
        BuildTrees(config, rng);
        Roads.RebuildEvacuationRouting();
    }

    public static CityLayout Build(WorldScaleConfig config) => new(config);

    public ZoneType ClassifyZone(float x, float z)
    {
        if (z <= SafeZoneZ) return ZoneType.MountainSafeZone;
        if (z <= WildernessStartZ) return ZoneType.Wilderness;

        float dxC = x - CentralParkCenter.X;
        float dzC = z - CentralParkCenter.Z;
        if (dxC * dxC + dzC * dzC <= (RoundaboutRadius - 4f) * (RoundaboutRadius - 4f))
            return ZoneType.CentralPark;

        // 椭圆外环大道以内为城市核心区
        float nx = x / BeltwayRadiusX;
        float nz = (z - UrbanCenterZ) / BeltwayRadiusZ;
        if (nx * nx + nz * nz <= 1.04f)
            return ZoneType.UrbanCore;

        return ZoneType.SuburbanRural;
    }

    private float SampleRawTerrainHeight(float x, float z)
    {
        // 城市外环大道及以内保持平整地面 y = 0
        float nx = x / (BeltwayRadiusX + 18f);
        float nz = (z - UrbanCenterZ) / (BeltwayRadiusZ + 18f);
        float radialSq = nx * nx + nz * nz;
        if (radialSq <= 1.0f && z > WildernessStartZ)
            return 0f;

        float xn = x / HalfSize;

        // 郊区与乡村带：轻微平缓起伏 (0 ~ 2.4m)
        if (z > WildernessStartZ)
        {
            float blend = Math.Clamp((MathF.Sqrt(radialSq) - 1.0f) * 2.2f, 0f, 1f);
            float gentleHill = (MathF.Sin(x * 0.014f + _seedPhaseX) * MathF.Cos(z * 0.014f + _seedPhaseZ) + 1f) * 1.15f;
            return gentleHill * blend;
        }

        // 旷野丘陵过渡带：从 0m 柔和爬升到北山入口 9m
        if (z > SafeZoneZ)
        {
            float t = Math.Clamp((WildernessStartZ - z) / MathF.Max(1f, WildernessStartZ - SafeZoneZ), 0f, 1f);
            float smooth = t * t * (3f - 2f * t);
            float baseSlope = smooth * 9.0f;
            float corridorMask = Math.Clamp((MathF.Abs(xn) - 0.44f) / 0.56f, 0f, 1f);
            float ridge = (MathF.Sin(x * 0.020f + _seedPhaseX) * 0.5f + 0.5f) * 7.5f * smooth * corridorMask;
            return baseSlope + ridge;
        }

        // 北部山脉与避难高地 (z <= SafeZoneZ)：在 z == SafeZoneZ 边界处与旷野带左右极限严格相等（零垂直断崖！）
        float mT = Math.Clamp((SafeZoneZ - z) / MathF.Max(1f, HalfSize + SafeZoneZ), 0f, 1f);
        float mBlend = mT * mT * (3f - 2f * mT);
        float borderMask = Math.Clamp((MathF.Abs(xn) - 0.44f) / 0.56f, 0f, 1f);
        float borderRidge = (MathF.Sin(x * 0.020f + _seedPhaseX) * 0.5f + 0.5f) * 7.5f * borderMask * (1f - mBlend);

        float valleyDist = MathF.Max(0f, MathF.Abs(xn) - 0.44f) * 1.75f + MathF.Max(0f, mT - 0.50f) * 1.65f;
        float mountainFactor = Math.Clamp(valleyDist, 0f, 1.35f);

        float peakNoise =
            (MathF.Sin(x * 0.018f + _seedPhaseX) * MathF.Cos(z * 0.020f + _seedPhaseZ) * 0.5f + 0.5f) * 30f +
            (MathF.Sin(x * 0.041f - z * 0.035f) * 0.5f + 0.5f) * 13f;

        return 9.0f + borderRidge + mT * 5.0f + mBlend * mountainFactor * mountainFactor * (14f + peakNoise);
    }

    /// <summary>
    /// 统一 3D 高度采样（内置郊区/山地民房地块局部拍平，使用 32×32 空间桶 O(1) 查询，防止斜坡悬空）
    /// </summary>
    public float SampleTerrainHeight(float x, float z)
    {
        float raw = SampleRawTerrainHeight(x, z);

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

    private void BuildOrganicRoadNetwork(WorldScaleConfig config)
    {
        // ============================================================
        // 1. 中央 8 边形环岛公园大道（Arterial，绕中央绿地平滑旋转）
        // ============================================================
        const int roundaboutSegs = 8;
        int[] rbNodes = new int[roundaboutSegs];
        for (int i = 0; i < roundaboutSegs; i++)
        {
            // i=0 正北(-Z), i=2 正东(+X), i=4 正南(+Z), i=6 正西(-X)
            float angle = -MathF.PI * 0.5f + i * (MathF.PI * 2f / roundaboutSegs);
            float rx = MathF.Cos(angle) * RoundaboutRadius;
            float rz = UrbanCenterZ + MathF.Sin(angle) * RoundaboutRadius;
            rbNodes[i] = Roads.AddNode($"中心环岛_{i}", rx, rz, isSafeZoneExit: false, isUrbanCore: true);
        }
        for (int i = 0; i < roundaboutSegs; i++)
            Roads.AddBidirectionalRoad(rbNodes[i], rbNodes[(i + 1) % roundaboutSegs], RoadType.Arterial);

        // ============================================================
        // 2. 城市外环弯曲大道（16 段平滑椭圆环城高速，自然环绕 CBD）
        // ============================================================
        const int beltSegs = 16;
        int[] beltNodes = new int[beltSegs];
        for (int i = 0; i < beltSegs; i++)
        {
            // i=0 正北, i=4 正东, i=8 正南, i=12 正西
            float angle = -MathF.PI * 0.5f + i * (MathF.PI * 2f / beltSegs);
            float bx = MathF.Cos(angle) * BeltwayRadiusX;
            float bz = UrbanCenterZ + MathF.Sin(angle) * BeltwayRadiusZ;
            beltNodes[i] = Roads.AddNode($"外环大道_{i}", bx, bz, isSafeZoneExit: false, isUrbanCore: true);
        }
        for (int i = 0; i < beltSegs; i++)
            Roads.AddBidirectionalRoad(beltNodes[i], beltNodes[(i + 1) % beltSegs], RoadType.Arterial);

        // ============================================================
        // 3. 城区中环街区环线（8 段平滑连接，在环岛与外环之间构成规整商业街块）
        // ============================================================
        float midRx = (RoundaboutRadius + BeltwayRadiusX) * 0.52f;
        float midRz = (RoundaboutRadius + BeltwayRadiusZ) * 0.52f;
        int[] midNodes = new int[8];
        for (int i = 0; i < 8; i++)
        {
            float angle = -MathF.PI * 0.5f + i * (MathF.PI * 2f / 8);
            float mx = MathF.Cos(angle) * midRx;
            float mz = UrbanCenterZ + MathF.Sin(angle) * midRz;
            midNodes[i] = Roads.AddNode($"内城街区_{i}", mx, mz, isSafeZoneExit: false, isUrbanCore: true);
        }
        for (int i = 0; i < 8; i++)
        {
            Roads.AddBidirectionalRoad(midNodes[i], midNodes[(i + 1) % 8], RoadType.Collector);
            // 放射主轴（东南西北 4 条为 Arterial 主干道，4 条对角线为 Collector 次干道）
            RoadType spokeType = (i % 2 == 0) ? RoadType.Arterial : RoadType.Collector;
            Roads.AddBidirectionalRoad(rbNodes[i], midNodes[i], spokeType);
            Roads.AddBidirectionalRoad(midNodes[i], beltNodes[i * 2], spokeType);
        }

        // 在内城东西南北四个象限补充支路，丰富城市路网层次
        if (config.Preset != WorldPreset.SmallTown)
        {
            for (int i = 0; i < 8; i++)
            {
                int nextBeltOdd = (i * 2 + 1) % beltSegs;
                Roads.AddBidirectionalRoad(midNodes[i], beltNodes[nextBeltOdd], RoadType.Collector);
            }
        }

        // 记录市中心商业超市（东侧中环旁）、市中心医院（西侧中环旁）与城市抗灾资料馆（中心环岛广场正中）
        SupermarketPoint = (midRx * 0.85f, UrbanCenterZ - 14f);
        HospitalPoint = (-midRx * 0.85f, UrbanCenterZ - 14f);
        LibraryPoint = (CentralParkCenter.X, CentralParkCenter.Z);

        // ============================================================
        // 4. 郊区与乡村蜿蜒公路（从外环向东、西、南柔和弯曲延展，并有弯曲郊区外联络线）
        // ============================================================
        int[] ruralOuterNodes = new int[10];
        int ruralOutIdx = 0;
        // 对应外环东、南、西侧 10 个出口节点（索引 3..13，避开正北旷野）
        for (int bIdx = 3; bIdx <= 13; bIdx++)
        {
            if (bIdx == 8) continue; // 正南用主干道单独延伸
            var start = Roads.Nodes[beltNodes[bIdx]];
            float angle = -MathF.PI * 0.5f + bIdx * (MathF.PI * 2f / beltSegs);
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);

            // 生成 2 段带轻微弯折的蜿蜒乡间公路
            float bend = ((bIdx % 2 == 0) ? 1f : -1f) * 0.14f;
            float r1 = HalfSize * 0.72f;
            float r2 = HalfSize * 0.88f;

            float x1 = Math.Clamp(MathF.Cos(angle + bend) * r1, -HalfSize * 0.90f, HalfSize * 0.90f);
            float z1 = Math.Clamp(UrbanCenterZ + MathF.Sin(angle + bend) * (r1 * 0.82f), WildernessStartZ + 12f, HalfSize * 0.86f);
            int n1 = Roads.AddNode($"乡村弯道A_{bIdx}", x1, z1);

            float x2 = Math.Clamp(MathF.Cos(angle - bend * 0.6f) * r2, -HalfSize * 0.92f, HalfSize * 0.92f);
            float z2 = Math.Clamp(UrbanCenterZ + MathF.Sin(angle - bend * 0.6f) * (r2 * 0.82f), WildernessStartZ + 18f, HalfSize * 0.90f);
            int n2 = Roads.AddNode($"乡村聚落_{bIdx}", x2, z2);

            Roads.AddBidirectionalRoad(beltNodes[bIdx], n1, RoadType.Rural);
            Roads.AddBidirectionalRoad(n1, n2, RoadType.Rural);

            if (ruralOutIdx < ruralOuterNodes.Length)
                ruralOuterNodes[ruralOutIdx++] = n2;
        }

        // 用弧形乡村外环线串联相邻乡村聚落，避免死胡同
        for (int i = 0; i + 1 < ruralOutIdx; i++)
        {
            var a = Roads.Nodes[ruralOuterNodes[i]];
            var b = Roads.Nodes[ruralOuterNodes[i + 1]];
            float dist = MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
            if (dist < HalfSize * 0.55f)
                Roads.AddBidirectionalRoad(ruralOuterNodes[i], ruralOuterNodes[i + 1], RoadType.Rural);
        }

        // 正南出城延伸大道
        int southGate = Roads.AddNode("南城入口", 0f, MathF.Min(HalfSize * 0.88f, UrbanCenterZ + BeltwayRadiusZ + HalfSize * 0.28f));
        Roads.AddBidirectionalRoad(beltNodes[8], southGate, RoadType.Arterial);
        Roads.AddBidirectionalRoad(southGate, ruralOuterNodes[4], RoadType.Rural);
        Roads.AddBidirectionalRoad(southGate, ruralOuterNodes[5], RoadType.Rural);

        // ============================================================
        // 5. 北部旷野弯曲出城高速 + 弧形横穿联络道 + 经典 S 形盘山公路
        // ============================================================
        // 三个北部出城口：西北外环(14)、正北外环(0)、东北外环(2)
        int[] northEntries = config.Preset == WorldPreset.SmallTown
            ? new[] { beltNodes[14], beltNodes[2] }
            : new[] { beltNodes[14], beltNodes[0], beltNodes[2] };

        float wildMidZ = (WildernessStartZ + SafeZoneZ) * 0.52f;
        float footHillZ = SafeZoneZ + 12f;
        float safeCampZ = SafeZoneZ - (HalfSize + SafeZoneZ) * 0.40f;

        int[] wildMidNodes = new int[northEntries.Length];
        int[] footHillNodes = new int[northEntries.Length];
        int[] campNodes = new int[northEntries.Length];

        for (int i = 0; i < northEntries.Length; i++)
        {
            var entry = Roads.Nodes[northEntries[i]];
            float curveDir = (i % 2 == 0) ? 1f : -1f;
            float sway = HalfSize * 0.085f * curveDir;

            // 旷野弯曲高速：3 段自然 S 型弧线穿越丘陵旷野
            float w1x = Math.Clamp(entry.X * 0.92f + sway * 0.7f, -HalfSize * 0.78f, HalfSize * 0.78f);
            float w1z = WildernessStartZ - (WildernessStartZ - wildMidZ) * 0.48f;
            int wn1 = Roads.AddNode($"旷野高速弯A_{i}", w1x, w1z);

            float w2x = Math.Clamp(entry.X * 0.84f - sway * 0.45f, -HalfSize * 0.76f, HalfSize * 0.76f);
            int wn2 = Roads.AddNode($"旷野高速中段_{i}", w2x, wildMidZ);
            wildMidNodes[i] = wn2;

            float fhx = Math.Clamp(entry.X * 0.78f + sway * 0.55f, -HalfSize * 0.72f, HalfSize * 0.72f);
            int fhNode = Roads.AddNode($"北山关口_{i}", fhx, footHillZ);
            footHillNodes[i] = fhNode;

            Roads.AddBidirectionalRoad(northEntries[i], wn1, RoadType.Arterial);
            Roads.AddBidirectionalRoad(wn1, wn2, RoadType.Arterial);
            Roads.AddBidirectionalRoad(wn2, fhNode, RoadType.Arterial);

            // S 形蜿蜒盘山公路爬升至北山避难高地营地（Arterial/Collector 铺装盘山道，普通车也能缓行上山）
            float s1x = Math.Clamp(fhx - curveDir * HalfSize * 0.08f, -HalfSize * 0.80f, HalfSize * 0.80f);
            float s1z = (footHillZ + safeCampZ) * 0.56f;
            int sn1 = Roads.AddNode($"盘山弯道A_{i}", s1x, s1z);

            float s2x = Math.Clamp(fhx + curveDir * HalfSize * 0.06f, -HalfSize * 0.80f, HalfSize * 0.80f);
            float s2z = (footHillZ + safeCampZ) * 0.28f + safeCampZ * 0.72f;
            int sn2 = Roads.AddNode($"盘山弯道B_{i}", s2x, s2z);

            float campX = Math.Clamp(fhx * 0.90f, -HalfSize * 0.62f, HalfSize * 0.62f);
            int campNode = Roads.AddNode($"北山避难营地_{i}", campX, safeCampZ, isSafeZoneExit: true);
            campNodes[i] = campNode;
            SafeZoneCamps.Add((campX, safeCampZ));

            Roads.AddBidirectionalRoad(fhNode, sn1, RoadType.Collector);
            Roads.AddBidirectionalRoad(sn1, sn2, RoadType.Collector);
            Roads.AddBidirectionalRoad(sn2, campNode, RoadType.Collector);
        }

        // 旷野中段弯曲乡村横穿联络道（允许堵车或断桥时在出城高速间绕行）
        for (int i = 0; i + 1 < wildMidNodes.Length; i++)
        {
            var a = Roads.Nodes[wildMidNodes[i]];
            var b = Roads.Nodes[wildMidNodes[i + 1]];
            int bendNode = Roads.AddNode($"旷野联络弯_{i}", (a.X + b.X) * 0.5f, (a.Z + b.Z) * 0.5f + 16f);
            Roads.AddBidirectionalRoad(wildMidNodes[i], bendNode, RoadType.Rural);
            Roads.AddBidirectionalRoad(bendNode, wildMidNodes[i + 1], RoadType.Rural);
        }

        // 北山避难高地之间的盘山土路（DirtTrack，仅越野车与步行可达）
        for (int i = 0; i + 1 < campNodes.Length; i++)
        {
            var a = Roads.Nodes[campNodes[i]];
            var b = Roads.Nodes[campNodes[i + 1]];
            int midRidge = Roads.AddNode($"北山脊土路_{i}", (a.X + b.X) * 0.5f, safeCampZ - 14f, isSafeZoneExit: true);
            Roads.AddBidirectionalRoad(campNodes[i], midRidge, RoadType.DirtTrack);
            Roads.AddBidirectionalRoad(midRidge, campNodes[i + 1], RoadType.DirtTrack);
        }

        // 东西郊区各连一条蜿蜒越野土路直绕北山外围
        int westTrailMid = Roads.AddNode("西麓越野弯道", -HalfSize * 0.78f, wildMidZ);
        int westCamp = Roads.AddNode("西山越野营地", -HalfSize * 0.64f, safeCampZ, isSafeZoneExit: true);
        Roads.AddBidirectionalRoad(beltNodes[13], westTrailMid, RoadType.DirtTrack);
        Roads.AddBidirectionalRoad(westTrailMid, westCamp, RoadType.DirtTrack);
        Roads.AddBidirectionalRoad(westCamp, campNodes[0], RoadType.DirtTrack);
        SafeZoneCamps.Add((-HalfSize * 0.64f, safeCampZ));

        int eastTrailMid = Roads.AddNode("东麓越野弯道", HalfSize * 0.78f, wildMidZ);
        int eastCamp = Roads.AddNode("东山越野营地", HalfSize * 0.64f, safeCampZ, isSafeZoneExit: true);
        Roads.AddBidirectionalRoad(beltNodes[3], eastTrailMid, RoadType.DirtTrack);
        Roads.AddBidirectionalRoad(eastTrailMid, eastCamp, RoadType.DirtTrack);
        Roads.AddBidirectionalRoad(eastCamp, campNodes[campNodes.Length - 1], RoadType.DirtTrack);
        SafeZoneCamps.Add((HalfSize * 0.64f, safeCampZ));

        // 收集城区与郊区道路人行道安全出生点（直接采样自真实道路人行道，确保 NPC 出生就在人行道上）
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

    private void BuildUrbanAndRuralBuildings(WorldScaleConfig config, Random rng)
    {
        int buildingId = 0;

        // 1. 沿所有铺装街道两侧自然排布建筑：CBD 内布摩天楼/商业楼，郊区乡村沿弯道两侧布独栋民房！
        // 建筑天然顺着街道切线朝向道路，既整齐又有弯曲都市与乡间风情，且 100% 严防占道重叠！
        for (int eIdx = 0; eIdx < Roads.Edges.Count; eIdx++)
        {
            var e = Roads.Edges[eIdx];
            if (e.Type == RoadType.DirtTrack) continue;

            var na = Roads.Nodes[e.FromNodeId];
            var nb = Roads.Nodes[e.ToNodeId];
            // 仅在城市核心与郊区乡村带建房（旷野与北山保持自然开阔）
            if (na.Z < WildernessStartZ - 4f && nb.Z < WildernessStartZ - 4f) continue;

            float dx = nb.X - na.X;
            float dz = nb.Z - na.Z;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 30f) continue;

            float ux = dx / len;
            float uz = dz / len;
            // 右侧法向量 right = (-uz, ux)
            float rx = -uz;
            float rz = ux;
            // 建筑面朝街道中心（朝向 -right）
            float facingRoadYaw = MathF.Atan2(-rx, -rz);

            bool isUrbanEdge = na.IsUrbanCore && nb.IsUrbanCore;
            float spacing = isUrbanEdge ? 25f : 27f;
            int slots = Math.Max(1, (int)((len - 22f) / spacing));

            for (int s = 0; s < slots; s++)
            {
                float t = (s + 0.5f) / slots;
                // 离路口保持安全退距，避免转角挡视野与占道
                float distFromEnd = MathF.Min(t * len, (1f - t) * len);
                if (distFromEnd < 16f) continue;

                // 郊区乡村留出 28% 自然庭院草地空隙
                if (!isUrbanEdge && rng.NextDouble() < 0.28) continue;

                float roadX = na.X + dx * t;
                float roadZ = na.Z + dz * t;
                if (roadZ < WildernessStartZ + 8f) continue;

                BuildingKind kind;
                float scale;
                float halfW;
                float halfD;
                int variant;

                float distToPark = MathF.Sqrt((roadX - CentralParkCenter.X) * (roadX - CentralParkCenter.X) + (roadZ - CentralParkCenter.Z) * (roadZ - CentralParkCenter.Z));

                if (isUrbanEdge)
                {
                    bool skyscraper = distToPark < BeltwayRadiusX * 0.65f && rng.NextDouble() < 0.52;
                    kind = skyscraper ? BuildingKind.Skyscraper : BuildingKind.Commercial;
                    if (skyscraper)
                    {
                        scale = 12.0f + (float)rng.NextDouble() * 3.8f; // 占地 ~16-21m，高 35-46m
                        halfW = 0.72f * scale;
                        halfD = 0.72f * scale;
                        variant = rng.Next(0, 5);
                    }
                    else
                    {
                        scale = 14.0f + (float)rng.NextDouble() * 3.8f; // 占地 ~13-17m，高 18-23m
                        halfW = 0.52f * scale;
                        halfD = 0.52f * scale;
                        variant = rng.Next(0, 8);
                    }
                }
                else
                {
                    kind = BuildingKind.SuburbanHouse;
                    scale = 9.5f + (float)rng.NextDouble() * 2.2f; // 占地 ~12-15m，高 8-10m
                    halfW = 0.68f * scale;
                    halfD = 0.62f * scale;
                    variant = rng.Next(0, 8);
                }

                float radiusFootprint = MathF.Sqrt(halfW * halfW + halfD * halfD);
                float setback = e.RoadWidthMeters * 0.5f + e.SidewalkWidthMeters + MathF.Max(halfW, halfD) + 3.5f;
                float bx = roadX + rx * setback;
                float bz = roadZ + rz * setback;

                if (MathF.Abs(bx) > HalfSize * 0.92f || bz > HalfSize * 0.90f || bz < WildernessStartZ + 10f)
                    continue;

                // 绝不盖进中心环岛公园内部
                float dPark = MathF.Sqrt((bx - CentralParkCenter.X) * (bx - CentralParkCenter.X) + (bz - CentralParkCenter.Z) * (bz - CentralParkCenter.Z));
                if (dPark < RoundaboutRadius + MathF.Max(halfW, halfD) + 6f)
                    continue;

                // 严查零占道（覆盖旋转后外接半径）与零建筑重叠
                if (IsNearAnyRoad(bx, bz, extraPadding: MathF.Max(halfW, halfD) + 2.5f))
                    continue;
                if (IsInsideAnyBuilding(bx, bz, padding: radiusFootprint * 0.85f + 2.0f))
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
                    RotationY: facingRoadYaw,
                    IsSupermarket: false,
                    IsHospital: false));
            }
        }

        // 2. 在北山避难高地营地旁布置少量避难木屋/应急站（严查不占盘山道）
        for (int i = 0; i < SafeZoneCamps.Count; i++)
        {
            var camp = SafeZoneCamps[i];
            float sx = camp.X + 20f;
            float sz = camp.Z - 14f;
            if (MathF.Abs(sx) < HalfSize * 0.88f && sz > -HalfSize * 0.90f && !IsNearAnyRoad(sx, sz, extraPadding: 9f) && !IsInsideAnyBuilding(sx, sz, padding: 9f))
            {
                float baseY = SampleRawTerrainHeight(sx, sz);
                Buildings.Add(new BuildingFootprint(
                    Id: buildingId++,
                    Kind: BuildingKind.MountainShelter,
                    VariantIndex: i % 4,
                    CenterX: sx,
                    CenterZ: sz,
                    BaseY: baseY,
                    HalfWidth: 6.0f,
                    HalfDepth: 5.5f,
                    Scale: 9.0f,
                    RotationY: 0f,
                    IsSupermarket: false,
                    IsHospital: false));
            }
        }
    }

    private void BuildTrees(WorldScaleConfig config, Random rng)
    {
        // 1. 中央环岛公园内林木环绕（中心留出 14.5m 半径给城市抗灾资料馆广场与建筑）
        for (int i = 0; i < 24; i++)
        {
            float ang = (float)(rng.NextDouble() * Math.PI * 2);
            float maxRad = MathF.Max(16f, RoundaboutRadius - 12f);
            float rad = 14.5f + (float)rng.NextDouble() * MathF.Max(2f, maxRad - 14.5f);
            float tx = CentralParkCenter.X + MathF.Cos(ang) * rad;
            float tz = CentralParkCenter.Z + MathF.Sin(ang) * rad;
            Trees.Add(new TreePlacement(tx, SampleTerrainHeight(tx, tz), tz, 11f + (float)rng.NextDouble() * 5f, (float)(rng.NextDouble() * Math.PI * 2), rng.NextDouble() < 0.65));
        }

        // 2. 旷野散落林木与北部山脉松林（严格避开全部弯曲道路与建筑）
        int wildTreeTarget = config.Preset == WorldPreset.LargeMetropolis ? 440 : (config.Preset == WorldPreset.SmallTown ? 180 : 300);
        for (int i = 0; i < wildTreeTarget * 3 && Trees.Count < wildTreeTarget + 24; i++)
        {
            float tx = (float)(rng.NextDouble() * 2 - 1) * HalfSize * 0.94f;
            float tz = -HalfSize * 0.95f + (float)rng.NextDouble() * (HalfSize * 0.95f + WildernessStartZ + 18f);

            if (IsNearAnyRoad(tx, tz, extraPadding: 5.5f)) continue;
            if (IsInsideAnyBuilding(tx, tz, padding: 4.5f)) continue;

            float ty = SampleTerrainHeight(tx, tz);
            Trees.Add(new TreePlacement(tx, ty, tz, 10.5f + (float)rng.NextDouble() * 6.5f, (float)(rng.NextDouble() * Math.PI * 2), rng.NextDouble() < 0.70));
        }

        // 3. 郊区乡村田野林带
        for (int i = 0; i < 160; i++)
        {
            float tx = (float)(rng.NextDouble() * 2 - 1) * HalfSize * 0.92f;
            float tz = WildernessStartZ + (float)rng.NextDouble() * (HalfSize * 0.90f - WildernessStartZ);
            if (ClassifyZone(tx, tz) != ZoneType.SuburbanRural) continue;
            if (IsNearAnyRoad(tx, tz, extraPadding: 4.0f)) continue;
            if (IsInsideAnyBuilding(tx, tz, padding: 4.0f)) continue;

            float ty = SampleTerrainHeight(tx, tz);
            Trees.Add(new TreePlacement(tx, ty, tz, 9.5f + (float)rng.NextDouble() * 5.0f, (float)(rng.NextDouble() * Math.PI * 2), rng.NextDouble() < 0.55));
        }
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

    public bool IsInsideAnyBuilding(float x, float z, float padding = 0f)
    {
        for (int i = 0; i < Buildings.Count; i++)
        {
            var b = Buildings[i];
            if (MathF.Abs(x - b.CenterX) <= b.HalfWidth + padding &&
                MathF.Abs(z - b.CenterZ) <= b.HalfDepth + padding)
                return true;
        }
        return false;
    }

    public (float x, float z) PushOutOfBuildings(float x, float z, float radius = 0.8f)
    {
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

    public bool IsNearAnyRoad(float x, float z, float extraPadding = 0f)
    {
        for (int i = 0; i < Roads.Edges.Count; i++)
        {
            var e = Roads.Edges[i];
            if (e.FromNodeId > e.ToNodeId) continue;
            var na = Roads.Nodes[e.FromNodeId];
            var nb = Roads.Nodes[e.ToNodeId];
            float halfBand = e.RoadWidthMeters * 0.5f + e.SidewalkWidthMeters + extraPadding;
            if (PointToSegmentDistSq(x, z, na.X, na.Z, nb.X, nb.Z) <= halfBand * halfBand)
                return true;
        }
        return false;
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
        return (px - cx) * (px - cx) + (pz - cz) * (pz - cz);
    }
}
