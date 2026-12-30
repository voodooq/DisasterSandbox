using Core.Simulation.Traffic;
using Core.Simulation.World;

namespace Core.Simulation.Spatial;

/// <summary>
/// 高分辨率步行导航代价网格（128×128，每格 ~7.5m）：
/// - 建筑占地格标为 Blocked(255)，确保行人绝对绕楼不穿墙；
/// - 道路两侧人行道标为最低代价 Cost=1，自然引导 1,000 名市民成群结队走人行道；
/// - 车行道中心标为高代价 Cost=6，仅在路口过街或避火时横穿马路。
/// </summary>
public sealed class NavigationGrid
{
    public const byte CostSidewalk = 1;
    public const byte CostCrosswalk = 2;
    public const byte CostPark = 2;
    public const byte CostOpenGround = 4;
    public const byte CostRoadway = 6;
    public const byte CostBlocked = 255;

    public int Resolution { get; }
    public float MapSize { get; }
    public float HalfSize { get; }
    public float CellSize { get; }

    public byte[] BaseCost { get; }

    public NavigationGrid(CityLayout layout, int resolution)
    {
        Resolution = Math.Max(32, resolution);
        MapSize = layout.MapSize;
        HalfSize = MapSize * 0.5f;
        CellSize = MapSize / Resolution;
        BaseCost = new byte[Resolution * Resolution];

        BakeFromLayout(layout);
    }

    private void BakeFromLayout(CityLayout layout)
    {
        int r = Resolution;

        // 1. 初始化各功能区基础步行代价
        for (int gz = 0; gz < r; gz++)
        {
            float wz = -HalfSize + (gz + 0.5f) * CellSize;
            for (int gx = 0; gx < r; gx++)
            {
                float wx = -HalfSize + (gx + 0.5f) * CellSize;
                ZoneType zone = layout.ClassifyZone(wx, wz);
                BaseCost[gz * r + gx] = zone == ZoneType.CentralPark ? CostPark : CostOpenGround;
            }
        }

        // 2. 光栅化道路：车行道高代价，两侧人行道最低代价(1)
        var roads = layout.Roads;
        for (int i = 0; i < roads.Edges.Count; i++)
        {
            var e = roads.Edges[i];
            if (e.FromNodeId > e.ToNodeId) continue;

            var na = roads.Nodes[e.FromNodeId];
            var nb = roads.Nodes[e.ToNodeId];
            float halfRoad = e.RoadWidthMeters * 0.5f;
            float outerSidewalk = halfRoad + e.SidewalkWidthMeters + CellSize * 0.65f;
            float innerRoad = MathF.Max(1.0f, halfRoad - 0.8f);

            int minX = Math.Clamp((int)((MathF.Min(na.X, nb.X) - outerSidewalk + HalfSize) / CellSize), 0, r - 1);
            int maxX = Math.Clamp((int)((MathF.Max(na.X, nb.X) + outerSidewalk + HalfSize) / CellSize), 0, r - 1);
            int minZ = Math.Clamp((int)((MathF.Min(na.Z, nb.Z) - outerSidewalk + HalfSize) / CellSize), 0, r - 1);
            int maxZ = Math.Clamp((int)((MathF.Max(na.Z, nb.Z) + outerSidewalk + HalfSize) / CellSize), 0, r - 1);

            float outerSq = outerSidewalk * outerSidewalk;
            float innerSq = innerRoad * innerRoad;

            for (int gz = minZ; gz <= maxZ; gz++)
            {
                float wz = -HalfSize + (gz + 0.5f) * CellSize;
                for (int gx = minX; gx <= maxX; gx++)
                {
                    float wx = -HalfSize + (gx + 0.5f) * CellSize;
                    float d2 = CityLayout.PointToSegmentDistSq(wx, wz, na.X, na.Z, nb.X, nb.Z);
                    if (d2 > outerSq) continue;

                    int idx = gz * r + gx;
                    if (e.Type == RoadType.DirtTrack)
                    {
                        // 盘山土路允许步行者直接沿路行走
                        BaseCost[idx] = CostSidewalk;
                    }
                    else if (d2 <= innerSq)
                    {
                        // 车行道仅在尚未被交叉口人行道标记时写入高代价
                        if (BaseCost[idx] != CostSidewalk)
                            BaseCost[idx] = CostRoadway;
                    }
                    else
                    {
                        BaseCost[idx] = CostSidewalk;
                    }
                }
            }
        }

        // 3. 在路口节点周边标记斑马线低代价带，使行人自然沿十字路口过马路
        for (int i = 0; i < roads.Nodes.Count; i++)
        {
            var node = roads.Nodes[i];
            float crossR = 11.5f;
            int minX = Math.Clamp((int)((node.X - crossR + HalfSize) / CellSize), 0, r - 1);
            int maxX = Math.Clamp((int)((node.X + crossR + HalfSize) / CellSize), 0, r - 1);
            int minZ = Math.Clamp((int)((node.Z - crossR + HalfSize) / CellSize), 0, r - 1);
            int maxZ = Math.Clamp((int)((node.Z + crossR + HalfSize) / CellSize), 0, r - 1);

            for (int gz = minZ; gz <= maxZ; gz++)
            {
                for (int gx = minX; gx <= maxX; gx++)
                {
                    int idx = gz * r + gx;
                    if (BaseCost[idx] == CostRoadway)
                        BaseCost[idx] = CostCrosswalk;
                }
            }
        }

        // 4. 光栅化所有建筑占位为硬障碍 Blocked(255)
        for (int i = 0; i < layout.Buildings.Count; i++)
        {
            var b = layout.Buildings[i];
            float pad = 0.5f;
            int minX = Math.Clamp((int)((b.CenterX - b.HalfWidth - pad + HalfSize) / CellSize), 0, r - 1);
            int maxX = Math.Clamp((int)((b.CenterX + b.HalfWidth + pad + HalfSize) / CellSize), 0, r - 1);
            int minZ = Math.Clamp((int)((b.CenterZ - b.HalfDepth - pad + HalfSize) / CellSize), 0, r - 1);
            int maxZ = Math.Clamp((int)((b.CenterZ + b.HalfDepth + pad + HalfSize) / CellSize), 0, r - 1);

            for (int gz = minZ; gz <= maxZ; gz++)
            {
                for (int gx = minX; gx <= maxX; gx++)
                {
                    BaseCost[gz * r + gx] = CostBlocked;
                }
            }
        }

        // 5. V2 东南深水海湾硬障碍阻挡：严禁平民走入深水区（浅滩仍允许紧急涉水避险）
        for (int gz = 0; gz < r; gz++)
        {
            float wz = -HalfSize + (gz + 0.5f) * CellSize;
            for (int gx = 0; gx < r; gx++)
            {
                float wx = -HalfSize + (gx + 0.5f) * CellSize;
                if (layout.IsInDeepWater(wx, wz))
                    BaseCost[gz * r + gx] = CostBlocked;
            }
        }
    }

    public int ToCellIndex(float worldX, float worldZ)
    {
        int gx = Math.Clamp((int)((worldX + HalfSize) / CellSize), 0, Resolution - 1);
        int gz = Math.Clamp((int)((worldZ + HalfSize) / CellSize), 0, Resolution - 1);
        return gz * Resolution + gx;
    }

    public bool IsBlocked(float worldX, float worldZ) => BaseCost[ToCellIndex(worldX, worldZ)] == CostBlocked;
}
