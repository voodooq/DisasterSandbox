using Core.Simulation.Disasters;

namespace Core.Simulation.Spatial;

/// <summary>
/// 高性能零 GC 流场寻路（Flow Field）：
/// 支持基于 128×128 NavigationGrid 的加权 Dijkstra 多汇点烘焙（人行道优先、硬绕建筑、动态绕火），
/// 千人同屏每帧 O(1) 采样平滑方向向量。
/// </summary>
public sealed class FlowField
{
    public int Resolution { get; }
    public float MapSize { get; }
    public float CellSize { get; }

    private readonly float[] _dirX;
    private readonly float[] _dirZ;
    private readonly int[] _dist;
    private readonly PriorityQueue<int, int> _openSet;

    public FlowField(int resolution, float mapSize)
    {
        Resolution = resolution;
        MapSize = mapSize;
        CellSize = mapSize / resolution;
        int n = resolution * resolution;
        _dirX = new float[n];
        _dirZ = new float[n];
        _dist = new int[n];
        _openSet = new PriorityQueue<int, int>(n / 2);
    }

    /// <summary>
    /// 基于高分辨率 NavigationGrid（建筑硬障碍 + 人行道低代价）与灾难火势网格烘焙多目标流场
    /// </summary>
    public void BakeToGoals(
        IReadOnlyList<(float X, float Z)> goals,
        NavigationGrid navGrid,
        WorldGridState? hazardGrid = null)
    {
        int r = Resolution;
        int n = r * r;
        Array.Fill(_dist, int.MaxValue);
        _openSet.Clear();

        float half = MapSize * 0.5f;
        byte[] baseCost = navGrid.BaseCost;

        for (int i = 0; i < goals.Count; i++)
        {
            int gx0 = Math.Clamp((int)((goals[i].X + half) / CellSize), 0, r - 1);
            int gz0 = Math.Clamp((int)((goals[i].Z + half) / CellSize), 0, r - 1);
            int idx0 = gz0 * r + gx0;

            // 若目标点恰巧落在建筑边缘，向周边一圈找首个可通行格
            if (baseCost[idx0] == NavigationGrid.CostBlocked)
                idx0 = FindNearestWalkable(gx0, gz0, baseCost, r);

            if (idx0 >= 0 && _dist[idx0] > 0)
            {
                _dist[idx0] = 0;
                _openSet.Enqueue(idx0, 0);
            }
        }

        // 4 邻域加权 Dijkstra（整数代价，极速无浮点堆开销）
        ReadOnlySpan<(int dx, int dz)> dirs = stackalloc (int, int)[] { (1, 0), (-1, 0), (0, 1), (0, -1) };

        while (_openSet.Count > 0)
        {
            _openSet.TryDequeue(out int cIdx, out int curDist);
            if (curDist > _dist[cIdx]) continue;

            int cx = cIdx % r;
            int cz = cIdx / r;

            for (int i = 0; i < dirs.Length; i++)
            {
                int nx = cx + dirs[i].dx;
                int nz = cz + dirs[i].dz;
                if ((uint)nx >= (uint)r || (uint)nz >= (uint)r) continue;

                int nIdx = nz * r + nx;
                byte cellCost = baseCost[nIdx];
                if (cellCost == NavigationGrid.CostBlocked) continue;

                int stepCost = cellCost * 10;

                if (hazardGrid != null)
                {
                    float wx = -half + (nx + 0.5f) * CellSize;
                    float wz = -half + (nz + 0.5f) * CellSize;
                    int hIdx = hazardGrid.ToCellIndex(wx, wz);
                    // 诚实感知全部物理环境危险场（火焰、原创异变毒雾/极温/辐射、高浓度病原体），不再对非火灾灾难失明
                    float hazard = MathF.Max(
                        hazardGrid.FireIntensity[hIdx],
                        MathF.Max(hazardGrid.AnomalyHazard[hIdx] * 0.90f, hazardGrid.PathogenDensity[hIdx] * 0.65f));
                    if (hazard > 0.15f)
                        stepCost += (int)(hazard * 420f);
                }

                int candDist = curDist + stepCost;
                if (candDist < _dist[nIdx])
                {
                    _dist[nIdx] = candDist;
                    _openSet.Enqueue(nIdx, candDist);
                }
            }
        }

        ComputeDirectionField(baseCost);
    }

    /// <summary>
    /// 保留单目标快捷烘焙方法以兼容旧调用
    /// </summary>
    public void BakeToGoal(float goalWorldX, float goalWorldZ, float[]? hazardCosts = null)
    {
        int r = Resolution;
        Array.Fill(_dist, int.MaxValue);
        _openSet.Clear();

        float half = MapSize * 0.5f;
        int gx0 = Math.Clamp((int)((goalWorldX + half) / CellSize), 0, r - 1);
        int gz0 = Math.Clamp((int)((goalWorldZ + half) / CellSize), 0, r - 1);
        int startIdx = gz0 * r + gx0;
        _dist[startIdx] = 0;
        _openSet.Enqueue(startIdx, 0);

        ReadOnlySpan<(int dx, int dz)> dirs = stackalloc (int, int)[] { (1, 0), (-1, 0), (0, 1), (0, -1) };

        while (_openSet.Count > 0)
        {
            _openSet.TryDequeue(out int cIdx, out int curDist);
            if (curDist > _dist[cIdx]) continue;
            int cx = cIdx % r;
            int cz = cIdx / r;

            for (int i = 0; i < dirs.Length; i++)
            {
                int nx = cx + dirs[i].dx;
                int nz = cz + dirs[i].dz;
                if ((uint)nx >= (uint)r || (uint)nz >= (uint)r) continue;
                int nIdx = nz * r + nx;
                int extraCost = (hazardCosts != null && nIdx < hazardCosts.Length && hazardCosts[nIdx] > 0.35f) ? 80 : 10;
                int candDist = curDist + extraCost;
                if (candDist < _dist[nIdx])
                {
                    _dist[nIdx] = candDist;
                    _openSet.Enqueue(nIdx, candDist);
                }
            }
        }

        ComputeDirectionField(baseCost: null);
    }

    private void ComputeDirectionField(byte[]? baseCost)
    {
        int r = Resolution;
        for (int gz = 0; gz < r; gz++)
        {
            for (int gx = 0; gx < r; gx++)
            {
                int idx = gz * r + gx;
                if (baseCost != null && baseCost[idx] == NavigationGrid.CostBlocked)
                {
                    _dirX[idx] = 0f;
                    _dirZ[idx] = 0f;
                    continue;
                }

                int bestDist = _dist[idx];
                float vx = 0f, vz = 0f;

                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dz == 0) continue;
                        int nx = gx + dx, nz = gz + dz;
                        if ((uint)nx >= (uint)r || (uint)nz >= (uint)r) continue;

                        int nIdx = nz * r + nx;
                        if (baseCost != null && baseCost[nIdx] == NavigationGrid.CostBlocked) continue;

                        // 防止斜向切角穿入建筑拐角
                        if (dx != 0 && dz != 0 && baseCost != null)
                        {
                            if (baseCost[gz * r + nx] == NavigationGrid.CostBlocked ||
                                baseCost[nz * r + gx] == NavigationGrid.CostBlocked)
                                continue;
                        }

                        int nd = _dist[nIdx];
                        if (nd < bestDist)
                        {
                            bestDist = nd;
                            vx = dx;
                            vz = dz;
                        }
                    }
                }

                float len = MathF.Sqrt(vx * vx + vz * vz);
                if (len > 0.001f)
                {
                    _dirX[idx] = vx / len;
                    _dirZ[idx] = vz / len;
                }
                else
                {
                    _dirX[idx] = 0f;
                    _dirZ[idx] = 0f;
                }
            }
        }
    }

    private static int FindNearestWalkable(int gx, int gz, byte[] baseCost, int r)
    {
        for (int rad = 1; rad <= 6; rad++)
        {
            for (int dz = -rad; dz <= rad; dz++)
            {
                for (int dx = -rad; dx <= rad; dx++)
                {
                    int nx = gx + dx, nz = gz + dz;
                    if ((uint)nx >= (uint)r || (uint)nz >= (uint)r) continue;
                    int idx = nz * r + nx;
                    if (baseCost[idx] != NavigationGrid.CostBlocked) return idx;
                }
            }
        }
        return -1;
    }

    /// <summary>
    /// 双线性插值采样流场方向（跳过零向量阻塞格），彻底消除跨格子边界时的方向跳变与抽动
    /// </summary>
    public (float dx, float dz) SampleDirection(float worldX, float worldZ)
    {
        float half = MapSize * 0.5f;
        float fx = (worldX + half) / CellSize - 0.5f;
        float fz = (worldZ + half) / CellSize - 0.5f;

        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, Resolution - 1);
        int z0 = Math.Clamp((int)MathF.Floor(fz), 0, Resolution - 1);
        int x1 = Math.Min(x0 + 1, Resolution - 1);
        int z1 = Math.Min(z0 + 1, Resolution - 1);

        float tx = Math.Clamp(fx - x0, 0f, 1f);
        float tz = Math.Clamp(fz - z0, 0f, 1f);

        float vx = 0f, vz = 0f;
        AccumulateCell(x0, z0, (1f - tx) * (1f - tz), ref vx, ref vz);
        AccumulateCell(x1, z0, tx * (1f - tz), ref vx, ref vz);
        AccumulateCell(x0, z1, (1f - tx) * tz, ref vx, ref vz);
        AccumulateCell(x1, z1, tx * tz, ref vx, ref vz);

        float len = MathF.Sqrt(vx * vx + vz * vz);
        if (len > 0.001f)
            return (vx / len, vz / len);

        int fallbackIdx = z0 * Resolution + x0;
        return (_dirX[fallbackIdx], _dirZ[fallbackIdx]);
    }

    private void AccumulateCell(int gx, int gz, float weight, ref float vx, ref float vz)
    {
        int idx = gz * Resolution + gx;
        float dx = _dirX[idx];
        float dz = _dirZ[idx];
        if (dx == 0f && dz == 0f) return;
        vx += dx * weight;
        vz += dz * weight;
    }
}
