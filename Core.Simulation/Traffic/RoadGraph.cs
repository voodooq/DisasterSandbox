namespace Core.Simulation.Traffic;

/// <summary>
/// 四级道路分类，决定路面宽度、人行道配置、自由流限速与越野通行权限
/// </summary>
public enum RoadType : byte
{
    Arterial = 0,   // 城市主干道 / 出城高速动脉（双向 4 车道 + 3m 人行道）
    Collector = 1,  // 城市次干道（双向 2 车道 + 2.5m 人行道）
    Rural = 2,      // 郊区 / 乡村支路（双向 2 车道 + 1.8m 路肩）
    DirtTrack = 3   // 北部盘山土路（单车道非铺装，仅越野车与步行可达）
}

public sealed class RoadNode
{
    public int Id { get; init; }
    public string Label { get; init; } = string.Empty;
    public float X { get; init; }
    public float Z { get; init; }
    public bool IsSafeZoneExit { get; init; }
    public bool IsUrbanCore { get; init; }
    public List<int> OutgoingEdgeIds { get; } = new();
}

public sealed class RoadEdge
{
    public int Id { get; init; }
    public int FromNodeId { get; init; }
    public int ToNodeId { get; init; }
    public RoadType Type { get; init; } = RoadType.Collector;
    public int Lanes { get; init; } = 2;              // 单向车道数（主干道 2，次干道/乡村 1，土路 1）
    public float RoadWidthMeters { get; init; } = 10f; // 双向总车行道宽度（米）
    public float SidewalkWidthMeters { get; init; } = 2.5f;
    public float LengthMeters { get; init; }
    public float FreeSpeedMps { get; init; } = 13f;
    public float BaseCapacity { get; init; } = 24f;
    public bool IsOffRoadOnly => Type == RoadType.DirtTrack;

    // 实时动态压力指标
    public float CurrentLoad { get; set; }
    public float Blockage { get; set; }           // [0, 0.96] 弃车/瓦砾/卡口堵塞度
    public float Integrity { get; set; } = 1f;    // [0, 1] 0 表示桥梁或路面损毁中断
    public float VisibilityFactor { get; set; } = 1f;

    public float EffectiveCapacity => MathF.Max(0.2f, BaseCapacity * (1f - Math.Clamp(Blockage, 0f, 0.96f)) * Integrity);

    /// <summary>
    /// 交通工程 BPR 四次方阻抗模型：车流超过有效容量后通行速度断崖式下跌
    /// </summary>
    public float ComputeActualSpeedMps(bool hasPriority = false)
    {
        if (Integrity <= 0.05f) return 0f;
        float ratio = CurrentLoad / EffectiveCapacity;
        float bpr = 1f + 0.15f * MathF.Pow(ratio, 4f);
        float speed = (FreeSpeedMps * VisibilityFactor) / bpr;

        // 特种救援车在非完全死锁时享有优先让行加速
        if (hasPriority && ratio < 1.8f)
            speed = MathF.Min(FreeSpeedMps, speed * 1.35f);

        return MathF.Max(0.45f, speed);
    }

    public float CongestionRatio => CurrentLoad / EffectiveCapacity;
    public bool IsDeadlocked => Integrity <= 0.05f || CongestionRatio >= 1.6f;
}

public sealed class RoadGraph
{
    public List<RoadNode> Nodes { get; } = new();
    public List<RoadEdge> Edges { get; } = new();

    public float PeakDeadlockShare { get; private set; }
    public int TotalAbandonedVehicles { get; set; }

    // 预计算的撤离最短路径表（节点 -> 下一步最优出边 ID），区分普通车与全地形越野车
    private int[] _evacNextEdgeNormal = Array.Empty<int>();
    private int[] _evacNextEdgeOffRoad = Array.Empty<int>();
    private float[] _evacDistNormal = Array.Empty<float>();
    private float[] _evacDistOffRoad = Array.Empty<float>();

    public int AddNode(string label, float x, float z, bool isSafeZoneExit = false, bool isUrbanCore = false)
    {
        int id = Nodes.Count;
        Nodes.Add(new RoadNode
        {
            Id = id,
            Label = label,
            X = x,
            Z = z,
            IsSafeZoneExit = isSafeZoneExit,
            IsUrbanCore = isUrbanCore
        });
        return id;
    }

    public void AddBidirectionalRoad(int nodeA, int nodeB, RoadType type)
    {
        var na = Nodes[nodeA];
        var nb = Nodes[nodeB];
        float len = MathF.Sqrt((na.X - nb.X) * (na.X - nb.X) + (na.Z - nb.Z) * (na.Z - nb.Z));
        if (len < 1f) return;

        // 统一对齐 Kenney City Kit (Roads) 20m 模块化方格路块（路面 15.6m + 双侧人行道各 2.2m = 20.0m），
        // 保持各等级道路在车道数、限速与 BPR 通行容量上的真实分层差异
        (int lanesPerDir, float roadWidth, float sidewalkWidth, float freeSpeed, float baseCap) = type switch
        {
            RoadType.Arterial  => (2, 15.6f, 2.2f, 18.0f, 26f),
            RoadType.Collector => (1, 15.6f, 2.2f, 12.5f, 14f),
            RoadType.Rural     => (1, 15.6f, 2.2f,  9.5f, 10f),
            _                  => (1, 12.0f, 1.5f,  7.5f,  6f)
        };

        // 容量按路段长度与车道数缩放，符合真实道路车辆容纳密度（设置合理下限确保短弯道段不误判死锁）
        float scaledCap = MathF.Max(8f, baseCap * MathF.Max(0.45f, len / 110f));

        AddDirectedEdge(nodeA, nodeB, type, lanesPerDir, roadWidth, sidewalkWidth, len, freeSpeed, scaledCap);
        AddDirectedEdge(nodeB, nodeA, type, lanesPerDir, roadWidth, sidewalkWidth, len, freeSpeed, scaledCap);
    }

    private void AddDirectedEdge(
        int fromId, int toId, RoadType type, int lanesPerDir,
        float roadWidth, float sidewalkWidth, float length, float freeSpeed, float capacity)
    {
        int id = Edges.Count;
        Edges.Add(new RoadEdge
        {
            Id = id,
            FromNodeId = fromId,
            ToNodeId = toId,
            Type = type,
            Lanes = lanesPerDir,
            RoadWidthMeters = roadWidth,
            SidewalkWidthMeters = sidewalkWidth,
            LengthMeters = length,
            FreeSpeedMps = freeSpeed,
            BaseCapacity = capacity
        });
        Nodes[fromId].OutgoingEdgeIds.Add(id);
    }

    /// <summary>
    /// 保留静态快捷构建方法以兼容旧单元测试
    /// </summary>
    public static RoadGraph BuildUrbanGrid(float mapSize)
    {
        var graph = new RoadGraph();
        float half = mapSize * 0.5f;
        int grid = 4;
        float step = (mapSize * 0.75f) / (grid - 1);
        float start = -mapSize * 0.375f;

        for (int gz = 0; gz < grid; gz++)
        {
            for (int gx = 0; gx < grid; gx++)
            {
                bool isNorthExit = gz == 0;
                graph.AddNode(
                    isNorthExit ? $"北山通道-{gx}" : $"城区路口-{gx}_{gz}",
                    start + gx * step,
                    isNorthExit ? -half * 0.82f : start + gz * step,
                    isSafeZoneExit: isNorthExit,
                    isUrbanCore: !isNorthExit);
            }
        }

        for (int gz = 0; gz < grid; gz++)
        {
            for (int gx = 0; gx < grid; gx++)
            {
                int a = gz * grid + gx;
                if (gx + 1 < grid)
                    graph.AddBidirectionalRoad(a, gz * grid + gx + 1, gz == 1 ? RoadType.Arterial : RoadType.Collector);
                if (gz + 1 < grid)
                    graph.AddBidirectionalRoad(a, (gz + 1) * grid + gx, gx == 1 ? RoadType.Arterial : RoadType.Collector);
            }
        }

        graph.RebuildEvacuationRouting();
        return graph;
    }

    /// <summary>
    /// 计算指定有向边上靠右行驶的世界坐标与前进朝向（彻底消除双向车流对撞穿模）
    /// </summary>
    public (float x, float z, float dirX, float dirZ) SampleVehiclePose(int edgeId, float progress, int laneSlot = 0)
    {
        var edge = Edges[edgeId];
        var na = Nodes[edge.FromNodeId];
        var nb = Nodes[edge.ToNodeId];

        float dx = nb.X - na.X;
        float dz = nb.Z - na.Z;
        float len = MathF.Max(0.001f, MathF.Sqrt(dx * dx + dz * dz));
        float ux = dx / len;
        float uz = dz / len;

        // 3D 右手坐标系（+X 右、-Z 北）：面向 (ux, uz) 时的右侧法向量为 (-uz, ux)
        float rx = -uz;
        float rz = ux;

        float laneOffset;
        if (edge.Type == RoadType.DirtTrack)
        {
            laneOffset = 0f;
        }
        else if (edge.Lanes >= 2)
        {
            // 双向 4 车道（单侧 8m）：内车道偏 2.1m，外车道偏 5.4m
            laneOffset = (laneSlot & 1) == 0 ? 2.1f : 5.4f;
        }
        else
        {
            // 双向 2 车道：严格靠右半幅中心行驶
            laneOffset = edge.RoadWidthMeters * 0.26f;
        }

        float t = Math.Clamp(progress, 0f, 1f);
        float cx = na.X + dx * t + rx * laneOffset;
        float cz = na.Z + dz * t + rz * laneOffset;
        return (cx, cz, ux, uz);
    }

    /// <summary>
    /// 计算指定有向边右侧人行道（或土路边缘）的世界坐标与切线方向，确保行人严格沿道路人行道顺滑行进
    /// </summary>
    public (float x, float z, float dirX, float dirZ) SampleSidewalkPose(int edgeId, float progress, float lateralJitter = 0f)
    {
        var edge = Edges[edgeId];
        var na = Nodes[edge.FromNodeId];
        var nb = Nodes[edge.ToNodeId];

        float dx = nb.X - na.X;
        float dz = nb.Z - na.Z;
        float len = MathF.Max(0.001f, MathF.Sqrt(dx * dx + dz * dz));
        float ux = dx / len;
        float uz = dz / len;

        // 与车辆完全一致的右侧法向量 right = (-uz, ux)，行人靠右人行道行进，双向行人天然分流不迎面顶牛
        float rx = -uz;
        float rz = ux;

        float sidewalkOffset = edge.Type == RoadType.DirtTrack
            ? (edge.RoadWidthMeters * 0.35f + lateralJitter * 0.6f)
            : (edge.RoadWidthMeters * 0.5f + edge.SidewalkWidthMeters * 0.5f + lateralJitter);

        float t = Math.Clamp(progress, 0f, 1f);
        float cx = na.X + dx * t + rx * sidewalkOffset;
        float cz = na.Z + dz * t + rz * sidewalkOffset;
        return (cx, cz, ux, uz);
    }

    /// <summary>
    /// 查找距离给定坐标最近的道路有向边（优先避开纯山路以用于城区初始化）
    /// </summary>
    public int FindNearestEdgeId(float x, float z, bool allowOffRoad = true)
    {
        int bestId = 0;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < Edges.Count; i++)
        {
            var e = Edges[i];
            if (!allowOffRoad && e.IsOffRoadOnly) continue;
            var na = Nodes[e.FromNodeId];
            var nb = Nodes[e.ToNodeId];
            float abx = nb.X - na.X;
            float abz = nb.Z - na.Z;
            float abLenSq = abx * abx + abz * abz;
            float t = abLenSq > 0.001f ? Math.Clamp(((x - na.X) * abx + (z - na.Z) * abz) / abLenSq, 0f, 1f) : 0f;
            float cx = na.X + abx * t;
            float cz = na.Z + abz * t;
            float d2 = (x - cx) * (x - cx) + (z - cz) * (z - cz);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                bestId = e.Id;
            }
        }
        return bestId;
    }

    /// <summary>
    /// 在指定坐标附近投影查找最近的一条无向路段对应的全部有向边（1~2 条），
    /// 消除双向边中点距离完全相等时仅命中索引较小边（50% 概率反向出发）的问题。
    /// </summary>
    public (int ForwardEdgeId, int ReverseEdgeId, float ProgressOnForward) FindNearestRoadEdgePair(
        float x,
        float z,
        bool allowOffRoad = true,
        Func<int, bool>? isEdgeAllowed = null)
    {
        int bestEdge = -1;
        float bestT = 0.5f;
        float bestD2 = float.MaxValue;

        for (int i = 0; i < Edges.Count; i++)
        {
            var e = Edges[i];
            if (!allowOffRoad && e.IsOffRoadOnly) continue;
            if (isEdgeAllowed != null && !isEdgeAllowed(i)) continue;
            var na = Nodes[e.FromNodeId];
            var nb = Nodes[e.ToNodeId];
            float abx = nb.X - na.X;
            float abz = nb.Z - na.Z;
            float abLenSq = abx * abx + abz * abz;
            float t = abLenSq > 0.001f ? Math.Clamp(((x - na.X) * abx + (z - na.Z) * abz) / abLenSq, 0f, 1f) : 0f;
            float cx = na.X + abx * t;
            float cz = na.Z + abz * t;
            float d2 = (x - cx) * (x - cx) + (z - cz) * (z - cz);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                bestEdge = i;
                bestT = t;
            }
        }

        if (bestEdge < 0) return (-1, -1, 0f);
        var fe = Edges[bestEdge];
        int revEdge = -1;
        var outs = Nodes[fe.ToNodeId].OutgoingEdgeIds;
        for (int i = 0; i < outs.Count; i++)
        {
            int cand = outs[i];
            if (Edges[cand].ToNodeId == fe.FromNodeId && (isEdgeAllowed == null || isEdgeAllowed(cand)))
            {
                revEdge = cand;
                break;
            }
        }
        return (bestEdge, revEdge, bestT);
    }

    /// <summary>
    /// 基于正向 Dijkstra 计算从指定路口出发前往目标坐标 (targetX, targetZ) 的真实最短路径第一跳与总估算路程。
    /// 将“节点→目标点”的直线剩余距离纳入终局评估，天然兼容建筑门前环/野地/人物等非节点目标；
    /// 若 startNodeId 本身已是最优最近节点，则 nextEdgeId 返回 -1。
    /// </summary>
    public bool TryComputeShortestPathToPoint(
        int startNodeId,
        float targetX,
        float targetZ,
        bool allowOffRoad,
        Func<int, float>? extraEdgeCost,
        bool skipBlockedForVehicle,
        out int nextEdgeId,
        out float bestTotalCost,
        Func<float, float, float>? terminalPenalty = null)
    {
        nextEdgeId = -1;
        bestTotalCost = float.PositiveInfinity;
        int n = Nodes.Count;
        if (startNodeId < 0 || startNodeId >= n) return false;

        float[] dist = new float[n];
        int[] firstEdge = new int[n];
        Array.Fill(dist, float.PositiveInfinity);
        Array.Fill(firstEdge, -1);

        dist[startNodeId] = 0f;
        var pq = new PriorityQueue<int, float>(n);
        pq.Enqueue(startNodeId, 0f);

        while (pq.Count > 0)
        {
            pq.TryDequeue(out int cur, out float curDist);
            if (curDist > dist[cur]) continue;

            var outs = Nodes[cur].OutgoingEdgeIds;
            for (int i = 0; i < outs.Count; i++)
            {
                int eid = outs[i];
                var e = Edges[eid];
                if (!allowOffRoad && e.IsOffRoadOnly) continue;
                if (e.Integrity <= 0.05f) continue;
                if (skipBlockedForVehicle && e.Blockage >= 0.90f) continue;

                float edgeCost = e.LengthMeters + (extraEdgeCost != null ? extraEdgeCost(eid) : 0f);
                float cand = curDist + MathF.Max(0.1f, edgeCost);
                int nextNode = e.ToNodeId;
                if (cand < dist[nextNode])
                {
                    dist[nextNode] = cand;
                    firstEdge[nextNode] = cur == startNodeId ? eid : firstEdge[cur];
                    pq.Enqueue(nextNode, cand);
                }
            }
        }

        // 以“路网累计代价 + 节点至目标的欧氏剩余距离 + 建筑遮挡绕楼惩罚”为总代价，杜绝隔着背墙误判为已最近
        for (int i = 0; i < n; i++)
        {
            if (float.IsPositiveInfinity(dist[i])) continue;
            var node = Nodes[i];
            float dx = node.X - targetX;
            float dz = node.Z - targetZ;
            float termPen = terminalPenalty != null ? terminalPenalty(node.X, node.Z) : 0f;
            float total = dist[i] + MathF.Sqrt(dx * dx + dz * dz) + termPen;
            if (total < bestTotalCost)
            {
                bestTotalCost = total;
                nextEdgeId = i == startNodeId ? -1 : firstEdge[i];
            }
        }

        return !float.IsPositiveInfinity(bestTotalCost);
    }

    /// <summary>
    /// 反向多源 Dijkstra：以所有北山安全出口为汇点，综合距离、路面完好度与当前拥堵度计算撤离最短路
    /// </summary>
    public void RebuildEvacuationRouting()
    {
        int n = Nodes.Count;
        if (n == 0) return;

        if (_evacNextEdgeNormal.Length != n)
        {
            _evacNextEdgeNormal = new int[n];
            _evacNextEdgeOffRoad = new int[n];
            _evacDistNormal = new float[n];
            _evacDistOffRoad = new float[n];
        }

        ComputeReverseDijkstra(allowOffRoad: false, _evacDistNormal, _evacNextEdgeNormal);
        ComputeReverseDijkstra(allowOffRoad: true, _evacDistOffRoad, _evacNextEdgeOffRoad);
    }

    private void ComputeReverseDijkstra(bool allowOffRoad, float[] dist, int[] nextEdge)
    {
        int n = Nodes.Count;
        Array.Fill(dist, float.PositiveInfinity);
        Array.Fill(nextEdge, -1);

        var pq = new PriorityQueue<int, float>(n);
        for (int i = 0; i < n; i++)
        {
            if (Nodes[i].IsSafeZoneExit)
            {
                dist[i] = 0f;
                pq.Enqueue(i, 0f);
            }
        }

        // 构建临时反向邻接查找（路网节点仅 ~60-120 个，耗时 < 0.05ms）
        var incoming = new List<int>[n];
        for (int i = 0; i < n; i++) incoming[i] = new List<int>(4);
        for (int eIdx = 0; eIdx < Edges.Count; eIdx++)
        {
            var e = Edges[eIdx];
            if (e.Integrity <= 0.05f) continue;
            if (!allowOffRoad && e.IsOffRoadOnly) continue;
            incoming[e.ToNodeId].Add(eIdx);
        }

        while (pq.Count > 0)
        {
            pq.TryDequeue(out int cur, out float curDist);
            if (curDist > dist[cur]) continue;

            var inEdges = incoming[cur];
            for (int i = 0; i < inEdges.Count; i++)
            {
                var e = Edges[inEdges[i]];
                float effSpeed = MathF.Max(0.8f, e.ComputeActualSpeedMps());
                // 估算通行时间（秒），自然引导车辆绕开严重拥堵或断毁路段
                float travelCost = e.LengthMeters / effSpeed;
                float cand = curDist + travelCost;
                if (cand < dist[e.FromNodeId])
                {
                    dist[e.FromNodeId] = cand;
                    nextEdge[e.FromNodeId] = e.Id;
                    pq.Enqueue(e.FromNodeId, cand);
                }
            }
        }
    }

    /// <summary>
    /// 查询节点通往最近安全出口的最优出边（撤离模式）
    /// </summary>
    public int GetEvacuationNextEdge(int nodeId, bool allowOffRoad)
    {
        if (nodeId < 0 || nodeId >= Nodes.Count) return -1;
        return allowOffRoad ? _evacNextEdgeOffRoad[nodeId] : _evacNextEdgeNormal[nodeId];
    }

    /// <summary>
    /// 日常通勤模式：在当前路口随机挑选一条非立即掉头的畅通出边巡航
    /// </summary>
    public int PickCruiseNextEdge(int currentNodeId, int previousNodeId, bool allowOffRoad, Random rng)
    {
        var outs = Nodes[currentNodeId].OutgoingEdgeIds;
        int bestFallback = -1;
        Span<int> candidates = stackalloc int[12];
        int count = 0;

        for (int i = 0; i < outs.Count; i++)
        {
            var e = Edges[outs[i]];
            if (e.Integrity <= 0.05f) continue;
            if (!allowOffRoad && e.IsOffRoadOnly) continue;
            if (e.ToNodeId == previousNodeId)
            {
                bestFallback = e.Id;
                continue;
            }
            // 随机巡游/过路车避开停机坪专用支路及其他非出口死胡同，防止反复拐进去原地掉头转圈
            var targetNode = Nodes[e.ToNodeId];
            if (!targetNode.IsSafeZoneExit && targetNode.OutgoingEdgeIds.Count <= 1)
            {
                if (bestFallback < 0) bestFallback = e.Id;
                continue;
            }
            if (count < candidates.Length)
                candidates[count++] = e.Id;
        }

        if (count > 0)
            return candidates[rng.Next(count)];

        return bestFallback;
    }

    public void ResetStepLoads()
    {
        for (int i = 0; i < Edges.Count; i++)
        {
            Edges[i].CurrentLoad = 0f;
            Edges[i].VisibilityFactor = 1f;
        }
    }

    public void SampleMetrics()
    {
        if (Edges.Count == 0) return;
        int deadlocked = 0;
        for (int i = 0; i < Edges.Count; i++)
            if (Edges[i].IsDeadlocked) deadlocked++;

        float share = (float)deadlocked / Edges.Count;
        if (share > PeakDeadlockShare) PeakDeadlockShare = share;
    }

    public RoadEdge FindNearestEdge(float x, float z)
    {
        RoadEdge best = Edges[0];
        float bestD2 = float.MaxValue;
        for (int i = 0; i < Edges.Count; i++)
        {
            var e = Edges[i];
            var na = Nodes[e.FromNodeId];
            var nb = Nodes[e.ToNodeId];
            float mx = (na.X + nb.X) * 0.5f;
            float mz = (na.Z + nb.Z) * 0.5f;
            float d2 = (mx - x) * (mx - x) + (mz - z) * (mz - z);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = e;
            }
        }
        return best;
    }
}
