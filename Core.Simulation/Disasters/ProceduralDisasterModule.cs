using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Traffic;

namespace Core.Simulation.Disasters;

/// <summary>
/// 通用参数化多维物理灾难演化引擎：
/// 将任意 DynamicDisasterProfile（无论源自本地大模型自由原创还是程序化多维随机工厂）
/// 实时转化为 7 种动态空间覆盖范围 + 7 维物理伤害/路网/载具/粮耗影响 + 3D 彩色异变特效。
/// </summary>
public sealed class ProceduralDisasterModule : IDisasterModule
{
    public DynamicDisasterProfile Profile { get; }
    public string Name => Profile.Name;
    public bool IsActive { get; private set; }
    public string CoverageSummary => Profile.GetCoverageSummary();
    public string MechanicBrief => Profile.BuildShortMechanicSummary();
    public float EstimatedCoveragePercent => Math.Clamp(Profile.CoverageRatio, 0.25f, 1.0f) * 100f;
    public float HazardIntensityScale { get; set; } = 1.0f;

    /// <summary>
    /// 暴露当前活跃空间核心坐标（供 3D 表现层精准渲染移动龙卷风漏斗柱/核心异象）
    /// </summary>
    public IReadOnlyList<(float X, float Z, float Radius)> GetActiveVisualCores()
    {
        if (!IsActive || _cores.Count == 0) return Array.Empty<(float, float, float)>();
        var list = new List<(float, float, float)>(_cores.Count);
        for (int i = 0; i < _cores.Count; i++)
            list.Add((_cores[i].X, _cores[i].Z, _cores[i].Radius));
        return list;
    }

    private readonly int _seed;
    private readonly Random _localRng;

    // 动态空间几何状态（按 7 种覆盖形态分别初始化）
    private readonly List<(float X, float Z, float Radius, float Vx, float Vz)> _cores = new(4);
    private float _frontDirX = 0f;
    private float _frontDirZ = -1f;
    private float _frontPosNormalized = -1.15f; // [-1.2, +1.2] 推进波阵位置
    private float _safeIslandX;
    private float _safeIslandZ;
    private float _encircleSafeRadius;
    private float _activeElapsedSec;
    private float _strikeTimerSec;
    private float _blackSwanTimerSec;
    private bool _blackSwanTriggered;
    private bool _sent20h;
    private bool _sent10h;
    private bool _sent3h;

    public ProceduralDisasterModule(DynamicDisasterProfile profile, int seed)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _seed = seed;
        _localRng = new Random(seed ^ 0x4F1BBCDC);
    }

    public void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour)
    {
        if (!_sent20h && remainingHours <= 20f)
        {
            _sent20h = true;
            // 提前把专家（医生/工程师/警察）拉入第一批异常感知者，激发早期分析
            for (int i = 0; i < npcs.Count; i++)
            {
                if (npcs[i].Role is AgentRole.Engineer or AgentRole.Doctor or AgentRole.Police)
                {
                    BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 0.62f, simHour);
                    npcs[i].PushMemory(simHour, $"[异常前兆] {Profile.PrecursorHint}", 0.78f);
                }
            }
        }

        if (!_sent10h && remainingHours <= 10f)
        {
            _sent10h = true;
            for (int i = 0; i < npcs.Count; i++)
                BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.OfficialBroadcast, 0.78f, simHour);
        }

        if (!_sent3h && remainingHours <= 3.5f)
        {
            _sent3h = true;
            for (int i = 0; i < npcs.Count; i += 2)
                BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 0.90f, simHour);
        }
    }

    public void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour)
    {
        if (IsActive) return;
        IsActive = true;
        _activeElapsedSec = 0f;

        // 注册本局 3D 异变雾场的视觉主题色
        grid.AnomalyColorR = Math.Clamp(Profile.ColorR, 0.08f, 1.0f);
        grid.AnomalyColorG = Math.Clamp(Profile.ColorG, 0.08f, 1.0f);
        grid.AnomalyColorB = Math.Clamp(Profile.ColorB, 0.08f, 1.0f);

        InitializeSpatialGeometry(grid);
        _strikeTimerSec = 2.5f;
        _blackSwanTimerSec = 42f + (float)_localRng.NextDouble() * 35f;

        // 初始化真实气象风场；若本局灾变含火热属性（FireHeat >= 0.35），只点燃 1~2 个真实局部起火点并按风向风速蔓延，
        // 彻底禁止第 1 帧把全图所有格子瞬间刷成火海！
        if (!grid.WindInitialized)
        {
            float windAng = (float)(_localRng.NextDouble() * Math.PI * 2);
            float windSpd = 5.5f + (float)_localRng.NextDouble() * 12.5f;
            grid.SetWind(MathF.Cos(windAng), MathF.Sin(windAng), windSpd);
        }

        string windTag = string.Empty;
        if (Profile.FireHeat >= 0.35f)
        {
            float half = grid.MapSize * 0.42f;
            int spotCount = Profile.CoverageRatio >= 0.72f ? 2 : 1;
            for (int s = 0; s < spotCount; s++)
            {
                float sx, sz;
                if (s < _cores.Count)
                {
                    sx = _cores[s].X;
                    sz = _cores[s].Z;
                }
                else
                {
                    sx = (float)(_localRng.NextDouble() * 2 - 1) * half;
                    sz = (float)(_localRng.NextDouble() * 2 - 1) * half;
                }
                grid.IgniteSpot(sx, sz, radiusCells: 1, peakIntensity: 0.86f * MathF.Min(1f, Profile.FireHeat + 0.15f), minFuel: 0.68f);
            }
            string[] fireCauses = { "极端干热雷击", "高压线路短路火花", "燃气管网破裂爆燃", "次生撞击引燃易燃物" };
            if (string.IsNullOrWhiteSpace(grid.IgnitionCauseSummary))
                grid.IgnitionCauseSummary = fireCauses[_localRng.Next(fireCauses.Length)];
            windTag = $" 局部起火({grid.IgnitionCauseSummary})，{grid.GetWindBrief()}";
        }

        string llmTag = Profile.GeneratedByLlm ? "🤖AI原创灾变" : "🌪️动态灾变";
        var (ax, az) = _cores.Count > 0 ? (_cores[0].X, _cores[0].Z) : (0f, 0f);
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Critical,
            $"⚠️ {llmTag}爆发：【{Profile.Name}】({Profile.GetCoverageSummary()})！{Profile.Description}{windTag}",
            ax, az));
    }

    private void InitializeSpatialGeometry(WorldGridState grid)
    {
        _cores.Clear();
        float half = grid.MapSize * 0.5f;
        float cov = Math.Clamp(Profile.CoverageRatio, 0.30f, 1.0f);

        switch (Profile.CoveragePattern)
        {
            case DisasterCoveragePattern.LocalizedCluster:
            {
                int count = cov >= 0.70f ? 4 : (cov >= 0.48f ? 3 : 2);
                float baseR = grid.MapSize * (0.14f + cov * 0.14f);
                for (int i = 0; i < count; i++)
                {
                    float x = (float)(_localRng.NextDouble() * 2 - 1) * half * 0.75f;
                    float z = (float)(_localRng.NextDouble() * 2 - 1) * half * 0.75f;
                    _cores.Add((x, z, baseR * (0.82f + (float)_localRng.NextDouble() * 0.35f), 0f, 0f));
                }
                break;
            }

            case DisasterCoveragePattern.SweepingFront:
            {
                // 360° 随机锋面推进方向（特别包含从北向南倒灌！）
                float ang = (float)(_localRng.NextDouble() * Math.PI * 2);
                _frontDirX = MathF.Cos(ang);
                _frontDirZ = MathF.Sin(ang);
                _frontPosNormalized = -1.15f;
                break;
            }

            case DisasterCoveragePattern.MovingEye:
            {
                int eyes = cov >= 0.62f ? 2 : 1;
                float eyeR = grid.MapSize * (0.15f + cov * 0.14f);
                for (int i = 0; i < eyes; i++)
                {
                    float x = (float)(_localRng.NextDouble() * 2 - 1) * half * 0.65f;
                    float z = (float)(_localRng.NextDouble() * 2 - 1) * half * 0.65f;
                    float dir = (float)(_localRng.NextDouble() * Math.PI * 2);
                    float spd = 9f + (float)_localRng.NextDouble() * 8f;
                    _cores.Add((x, z, eyeR, MathF.Cos(dir) * spd, MathF.Sin(dir) * spd));
                }
                break;
            }

            case DisasterCoveragePattern.PincerEncirclement:
            {
                // 随机选定城中/郊区/山地某处作为最后收缩安全岛
                _safeIslandX = (float)(_localRng.NextDouble() * 2 - 1) * half * 0.45f;
                _safeIslandZ = (float)(_localRng.NextDouble() * 2 - 1) * half * 0.45f;
                _encircleSafeRadius = grid.MapSize * 0.62f;
                break;
            }

            case DisasterCoveragePattern.SafeZoneAmbush:
            {
                // 逆向异变：直接先在北山高地避难带与市中心广场同时爆发！
                float r1 = grid.MapSize * (0.16f + cov * 0.14f);
                _cores.Add(((float)(_localRng.NextDouble() * 2 - 1) * half * 0.45f, -half * 0.74f, r1, 0f, 0f));
                _cores.Add(((float)(_localRng.NextDouble() * 2 - 1) * half * 0.25f, 0f, r1 * 0.85f, 0f, 0f));
                break;
            }

            case DisasterCoveragePattern.ScatteredStrikes:
            {
                // 1 个偏置重心用于划定重点打击覆盖带
                float cx = (float)(_localRng.NextDouble() * 2 - 1) * half * 0.35f;
                float cz = (float)(_localRng.NextDouble() * 2 - 1) * half * 0.35f;
                _cores.Add((cx, cz, grid.MapSize * (0.28f + cov * 0.35f), 0f, 0f));
                break;
            }

            case DisasterCoveragePattern.CitywideBlanket:
            default:
                break;
        }
    }

    /// <summary>
    /// 评估当前世界坐标 (wx, wz) 是否处于本局动态灾难覆盖范围内及强度 [0, 1]
    /// </summary>
    public float EvaluateSpatialIntensity(float wx, float wz, float mapSize)
    {
        float half = mapSize * 0.5f;
        float cov = Math.Clamp(Profile.CoverageRatio, 0.30f, 1.0f);

        switch (Profile.CoveragePattern)
        {
            case DisasterCoveragePattern.LocalizedCluster:
            case DisasterCoveragePattern.MovingEye:
            case DisasterCoveragePattern.SafeZoneAmbush:
            {
                float maxVal = 0f;
                float growth = Profile.CoveragePattern == DisasterCoveragePattern.MovingEye
                    ? 1.0f
                    : (1.0f + MathF.Min(0.45f, _activeElapsedSec * 0.0022f));
                for (int i = 0; i < _cores.Count; i++)
                {
                    var c = _cores[i];
                    float rad = c.Radius * growth;
                    float dx = wx - c.X;
                    float dz = wz - c.Z;
                    float d = MathF.Sqrt(dx * dx + dz * dz);
                    if (d < rad)
                    {
                        float t = 1f - d / rad;
                        float val = MathF.Sqrt(t) * 0.95f;
                        if (val > maxVal) maxVal = val;
                    }
                }
                return maxVal;
            }

            case DisasterCoveragePattern.SweepingFront:
            {
                // 沿推进轴投影到 [-1, 1]
                float proj = (wx * _frontDirX + wz * _frontDirZ) / MathF.Max(1f, half);
                float bandWidth = 0.55f + cov * 0.85f;
                float distBehindFront = _frontPosNormalized - proj;
                if (distBehindFront >= 0f && distBehindFront <= bandWidth)
                {
                    float edge = MathF.Min(distBehindFront / 0.18f, (bandWidth - distBehindFront) / 0.25f);
                    return Math.Clamp(edge, 0.25f, 0.96f);
                }
                return 0f;
            }

            case DisasterCoveragePattern.PincerEncirclement:
            {
                float dx = wx - _safeIslandX;
                float dz = wz - _safeIslandZ;
                float dist = MathF.Sqrt(dx * dx + dz * dz);
                if (dist > _encircleSafeRadius)
                {
                    float depth = (dist - _encircleSafeRadius) / MathF.Max(20f, mapSize * 0.16f);
                    return Math.Clamp(0.35f + depth * 0.65f, 0.35f, 0.98f);
                }
                return 0f;
            }

            case DisasterCoveragePattern.ScatteredStrikes:
            {
                if (_cores.Count == 0) return 0.35f;
                var c = _cores[0];
                float dx = wx - c.X;
                float dz = wz - c.Z;
                float d = MathF.Sqrt(dx * dx + dz * dz);
                return d <= c.Radius ? (0.35f + 0.30f * (1f - d / c.Radius)) : 0f;
            }

            case DisasterCoveragePattern.CitywideBlanket:
            default:
            {
                // 全城波峰笼罩：强度随时间在 [0.28, 0.95] 间周期性波动，按覆盖比略有空间不均匀隙缝
                float wave = 0.58f + 0.36f * MathF.Sin(_activeElapsedSec * 0.085f + (_seed % 7));
                float spatialRipple = 0.80f + 0.20f * MathF.Sin(wx * 0.015f + _activeElapsedSec * 0.03f) * MathF.Cos(wz * 0.015f);
                float coverageThreshold = (1.0f - cov) * 0.55f;
                float val = wave * spatialRipple - coverageThreshold;
                return Math.Clamp(val, 0f, 0.96f);
            }
        }
    }

    public void OnGridTick(WorldGridState grid, float dtSec)
    {
        if (!IsActive) return;
        _activeElapsedSec += dtSec;

        float half = grid.MapSize * 0.46f;
        float cov = Math.Clamp(Profile.CoverageRatio, 0.30f, 1.0f);

        // 推进动态空间形态坐标
        if (Profile.CoveragePattern == DisasterCoveragePattern.SweepingFront)
        {
            _frontPosNormalized += (0.010f + cov * 0.006f) * dtSec;
            if (_frontPosNormalized > 1.85f) _frontPosNormalized = -1.10f; // 周期性次生波阵
        }
        else if (Profile.CoveragePattern == DisasterCoveragePattern.MovingEye)
        {
            for (int i = 0; i < _cores.Count; i++)
            {
                var c = _cores[i];
                float nx = c.X + c.Vx * dtSec;
                float nz = c.Z + c.Vz * dtSec;
                float vx = c.Vx, vz = c.Vz;
                if (nx < -half || nx > half) { vx = -vx; nx = Math.Clamp(nx, -half, half); }
                if (nz < -half || nz > half) { vz = -vz; nz = Math.Clamp(nz, -half, half); }
                // 轻度曲线偏转形成自然游走轨迹
                float turn = 0.12f * dtSec * (i % 2 == 0 ? 1f : -1f);
                float cos = MathF.Cos(turn), sin = MathF.Sin(turn);
                float rvx = vx * cos - vz * sin;
                float rvz = vx * sin + vz * cos;
                _cores[i] = (nx, nz, c.Radius, rvx, rvz);
            }
        }
        else if (Profile.CoveragePattern == DisasterCoveragePattern.PincerEncirclement)
        {
            float minSafe = grid.MapSize * MathF.Max(0.10f, 0.36f - cov * 0.24f);
            _encircleSafeRadius = MathF.Max(minSafe, _encircleSafeRadius - 0.95f * dtSec);
        }

        // 刷新网格物理场（40×40=1600 格，极低 CPU 开销）
        int n = grid.AnomalyHazard.Length;
        bool writesFire = Profile.FireHeat >= 0.35f;
        bool writesPathogen = Profile.ToxicBio >= 0.45f || Profile.BioMutation >= 0.45f;
        float anomalyScale = MathF.Max(
            MathF.Max(Profile.ToxicBio, Profile.ThermalExtreme),
            MathF.Max(Profile.EmpDisrupt * 0.85f, MathF.Max(Profile.KineticShock * 0.65f, Profile.BioMutation)));
        if (anomalyScale < 0.25f && !writesFire) anomalyScale = 0.65f;

        float intensityScale = Math.Clamp(HazardIntensityScale, 0.45f, 1.0f);
        for (int idx = 0; idx < n; idx++)
        {
            var (wx, wz) = grid.CellToWorldCenter(idx);
            float intensity = EvaluateSpatialIntensity(wx, wz, grid.MapSize) * intensityScale;

            if (intensity > 0.04f)
            {
                float targetAnom = intensity * anomalyScale;
                grid.AnomalyHazard[idx] = MathF.Max(grid.AnomalyHazard[idx] * (1f - 0.15f * dtSec), targetAnom);

                if (writesPathogen)
                {
                    float pathCap = intensity * MathF.Max(Profile.ToxicBio, Profile.BioMutation) * 0.85f;
                    grid.PathogenDensity[idx] = MathF.Max(grid.PathogenDensity[idx], pathCap);
                }
            }
            else
            {
                grid.AnomalyHazard[idx] = MathF.Max(0f, grid.AnomalyHazard[idx] - 0.06f * dtSec);
            }
        }

        // 含火热属性的灾变绝不瞬时铺满全屏火焰，改为从起火点出发、由真实风向风速逐格蔓延并在燃料耗尽后自然熄灭！
        if (writesFire)
        {
            grid.StepWindDrivenFireSpread(dtSec, spreadMultiplier: Math.Clamp(Profile.FireHeat * 1.15f * intensityScale, 0.35f, 1.35f));
        }
    }

    public void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec)
    {
        if (!IsActive) return;
        float disrupt = MathF.Max(Profile.EmpDisrupt, Profile.KineticShock * 0.85f);
        float visLoss = MathF.Max(Profile.ToxicBio, Profile.ThermalExtreme);
        if (disrupt < 0.15f && visLoss < 0.20f) return;

        for (int i = 0; i < roadGraph.Edges.Count; i++)
        {
            var e = roadGraph.Edges[i];
            var na = roadGraph.Nodes[e.FromNodeId];
            var nb = roadGraph.Nodes[e.ToNodeId];
            int idx = grid.ToCellIndex((na.X + nb.X) * 0.5f, (na.Z + nb.Z) * 0.5f);
            float h = MathF.Max(grid.AnomalyHazard[idx], grid.FireIntensity[idx]);
            if (h <= 0.20f) continue;

            if (visLoss >= 0.20f)
                e.VisibilityFactor = MathF.Min(e.VisibilityFactor, MathF.Max(0.30f, 1f - h * visLoss * 0.55f));
            if (disrupt >= 0.30f && h > 0.45f)
            {
                e.Integrity = MathF.Max(0.15f, e.Integrity - h * disrupt * 0.010f * dtSec);
                e.Blockage = MathF.Min(0.88f, e.Blockage + h * disrupt * 0.008f * dtSec);
            }
        }
    }

    public void OnEntityTick(
        WorldGridState grid,
        IReadOnlyList<NPCAgent> npcs,
        IReadOnlyList<VehicleAgent> vehicles,
        float dtSec,
        float simHour,
        Random rng)
    {
        if (!IsActive) return;

        // 1. 局中随机黑天鹅突变（覆盖范围偏移/爆发次生核心，打破静态避险套路）
        _blackSwanTimerSec -= dtSec;
        if (!_blackSwanTriggered && _blackSwanTimerSec <= 0f)
        {
            _blackSwanTriggered = true;
            TriggerMidRunAnomalyShift(grid, npcs, rng);
        }

        // 2. 周期瞬时冲击波/天降陨石/电浆/毒雾爆裂 VFX 与局部爆发打击
        bool hasStrikes = Profile.KineticShock >= 0.25f || Profile.CoveragePattern == DisasterCoveragePattern.ScatteredStrikes;
        if (hasStrikes)
        {
            _strikeTimerSec -= dtSec;
            if (_strikeTimerSec <= 0f)
            {
                float rate = Math.Clamp(Profile.KineticShock + (Profile.CoveragePattern == DisasterCoveragePattern.ScatteredStrikes ? 0.35f : 0f), 0.25f, 1.2f);
                _strikeTimerSec = Math.Clamp(11.5f - rate * 5.0f, 3.8f, 10.0f) + (float)rng.NextDouble() * 3.0f;
                ExecuteDynamicStrike(grid, npcs, vehicles, simHour, rng);
            }
        }

        // 3. EMP / 极端地形对覆盖区内载具电子与机动的实时冲击
        if (Profile.EmpDisrupt >= 0.35f)
        {
            for (int vIdx = 0; vIdx < vehicles.Count; vIdx++)
            {
                var v = vehicles[vIdx];
                if (v.IsAbandoned || v.IsDestroyed) continue;
                float h = EvaluateSpatialIntensity(v.X, v.Z, grid.MapSize);
                if (h > 0.48f && rng.NextDouble() < 0.045f * Profile.EmpDisrupt * h * dtSec)
                {
                    v.OutOfFuel = true;
                    v.IsAbandoned = true;
                    v.CurrentSpeedMps = 0f;
                    for (int p = 0; p < v.PassengerIds.Count; p++)
                    {
                        int pid = v.PassengerIds[p];
                        if (pid >= 0 && pid < npcs.Count)
                        {
                            npcs[pid].VehicleId = null;
                            npcs[pid].PushMemory(simHour, $"车辆受【{Profile.Name}】强干扰熄火抛锚，被迫下车徒步！", 0.88f);
                        }
                    }
                    v.PassengerIds.Clear();
                }
            }
        }

        // 4. 覆盖区内 NPC 持续多维物理伤害、粮食加速消耗、变异感染与自制工具克制结算
        float entityScale = Math.Clamp(HazardIntensityScale, 0.45f, 1.0f);
        for (int i = 0; i < npcs.Count; i++)
        {
            var npc = npcs[i];
            if (!npc.IsAlive || npc.HasEscapedRegion) continue;

            float intensity = EvaluateSpatialIntensity(npc.X, npc.Z, grid.MapSize) * entityScale;
            if (intensity <= 0.14f) continue;

            // 粮食腐败/极温耗能：按真实物理时间尺度结算（不再 3 小时把干粮蒸发殆尽），完好保温/密封掩体可有效保护储粮
            if (Profile.SupplySpoilage > 0.20f || Profile.ThermalExtreme > 0.35f)
            {
                float spoilShield = MathF.Max(npc.ActiveShelterThermalMitigation, npc.ActiveShelterBioMitigation) * 0.72f;
                float drain = (Profile.SupplySpoilage * 0.0040f + Profile.ThermalExtreme * 0.0022f) * MathF.Max(0.20f, 1f - spoilShield) * intensity * dtSec;
                npc.SuppliesDays = MathF.Max(0f, npc.SuppliesDays - drain);
            }

            // 生物感染/孢子异变（受密闭隔离舱、医疗工具及体质免疫系数共同影响）
            if (Profile.BioMutation >= 0.35f && npc.InfectionState == HealthInfectionState.Susceptible)
            {
                float medProt = MathF.Max(npc.ActiveMedicalProtection, npc.ActiveShelterBioMitigation);
                float infectProb = 0.025f * Profile.BioMutation * intensity * npc.InfectionSusceptibility * MathF.Max(0.10f, 1f - medProt * 0.85f) * dtSec;
                if (rng.NextDouble() < infectProb)
                {
                    npc.InfectionState = HealthInfectionState.Infected;
                    npc.PushMemory(simHour, $"暴露于【{Profile.Name}】高危区出现异变感染症状！", 0.92f);
                }
            }

            // 多维持续环境掉血（各维度分别受对应自制工具与自建防空洞/隔离舱克制！）
            float rawDps = 0f;
            if (Profile.FireHeat > 0.15f)
            {
                float fireProt = MathF.Max(npc.EquippedTool != null ? npc.EquippedTool.FireSuppression * 0.65f : 0f, npc.ActiveShelterFireMitigation);
                rawDps += Profile.FireHeat * 0.024f * MathF.Max(0.12f, 1f - fireProt);
            }
            if (Profile.ToxicBio > 0.15f)
            {
                float medProt = MathF.Max(npc.ActiveMedicalProtection * 0.72f, npc.ActiveShelterBioMitigation);
                rawDps += Profile.ToxicBio * 0.022f * MathF.Max(0.12f, 1f - medProt);
            }
            if (Profile.ThermalExtreme > 0.15f)
            {
                float shelterProt = MathF.Max(npc.CurrentAction == ActionType.FortifyShelter ? 0.45f : 0f, npc.ActiveShelterThermalMitigation);
                float toolProt = npc.EquippedTool != null
                    ? MathF.Max(npc.EquippedTool.BlastShielding, npc.EquippedTool.MedicalProtection) * 0.45f
                    : 0f;
                rawDps += Profile.ThermalExtreme * 0.020f * MathF.Max(0.12f, 1f - MathF.Max(shelterProt, toolProt));
            }
            if (Profile.KineticShock > 0.25f)
            {
                float shieldProt = MathF.Max(npc.ActiveBlastShield * 0.65f + (npc.CurrentAction == ActionType.FortifyShelter ? 0.30f : 0f), npc.ActiveShelterBlastMitigation);
                rawDps += Profile.KineticShock * 0.012f * MathF.Max(0.14f, 1f - shieldProt);
            }
            if (rawDps < 0.008f)
                rawDps = 0.014f * MathF.Max(0.18f, 1f - MathF.Max(npc.ActiveShelterBlastMitigation, npc.ActiveShelterThermalMitigation));

            // 乘车可提供轻微短时车厢遮挡（30%）
            if (npc.VehicleId != null) rawDps *= 0.70f;

            float dmg = npc.ScaleIncomingDamage(rawDps * intensity * dtSec);
            if (dmg > 0f)
            {
                npc.Health -= dmg;
                npc.Panic = Math.Clamp(npc.Panic + intensity * 0.05f * dtSec, 0f, 1f);
                if (npc.Health <= 0f)
                {
                    KillByDynamicAnomaly(npc, simHour, $"在【{Profile.Name}】覆盖区内因{Profile.DeathCauseLabel}遇难");
                }
            }
        }
    }

    private void ExecuteDynamicStrike(
        WorldGridState grid,
        IReadOnlyList<NPCAgent> npcs,
        IReadOnlyList<VehicleAgent> vehicles,
        float simHour,
        Random rng)
    {
        float half = grid.MapSize * 0.44f;
        float tx, tz;
        if (_cores.Count > 0 && rng.NextDouble() < 0.70)
        {
            var anchor = _cores[rng.Next(_cores.Count)];
            float ang = (float)(rng.NextDouble() * Math.PI * 2);
            float dist = (float)rng.NextDouble() * anchor.Radius;
            tx = Math.Clamp(anchor.X + MathF.Cos(ang) * dist, -half, half);
            tz = Math.Clamp(anchor.Z + MathF.Sin(ang) * dist, -half, half);
        }
        else
        {
            tx = (float)(rng.NextDouble() * 2 - 1) * half;
            tz = (float)(rng.NextDouble() * 2 - 1) * half;
        }

        float strikeRadius = grid.CellSize * (1.15f + Profile.CoverageRatio * 0.75f);
        DisasterVfxType vfxType = Profile.StrikeVfxStyle.ToLowerInvariant() switch
        {
            "beam"      => DisasterVfxType.OrbitalBeam,
            "meteor"    => DisasterVfxType.MeteorImpact,
            "lightning" => DisasterVfxType.LightningArc,
            "explosion" => DisasterVfxType.BombExplosion,
            "plume"     => DisasterVfxType.ToxicPlume,
            _           => DisasterVfxType.ShockRing
        };
        grid.PendingVfxEvents.Add(new DisasterVfxEvent(vfxType, tx, tz, strikeRadius, 0.90f));

        int cIdx = grid.ToCellIndex(tx, tz);
        grid.AnomalyHazard[cIdx] = MathF.Max(grid.AnomalyHazard[cIdx], 0.92f);
        if (Profile.FireHeat >= 0.30f)
            grid.FireIntensity[cIdx] = MathF.Max(grid.FireIntensity[cIdx], 0.78f);

        float r2 = strikeRadius * strikeRadius;
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive || n.HasEscapedRegion) continue;
            float dx = n.X - tx;
            float dz = n.Z - tz;
            if (dx * dx + dz * dz > r2) continue;

            float dmg = (0.35f + Profile.KineticShock * 0.45f) * (n.CurrentAction == ActionType.FortifyShelter ? 0.55f : 1.0f);
            if (n.ActiveShelterBlastMitigation > 0.05f)
                dmg *= MathF.Max(0.15f, 1f - n.ActiveShelterBlastMitigation);
            float shield = MathF.Max(n.ActiveBlastShield, n.ActiveMedicalProtection * 0.5f);
            if (shield > 0.1f && n.EquippedTool != null)
            {
                dmg *= MathF.Max(0.28f, 1f - shield * 0.65f);
                n.EquippedTool.Durability = MathF.Max(0f, n.EquippedTool.Durability - 0.18f);
                n.ToolSavesCount++;
            }
            n.Health -= n.ScaleIncomingDamage(dmg);
            n.Panic = Math.Clamp(n.Panic + 0.35f, 0f, 1f);
            if (n.Health <= 0f)
                KillByDynamicAnomaly(n, simHour, $"遭【{Profile.Name}】突发冲击波击中（{Profile.DeathCauseLabel}）");
            else if (Profile.KineticShock >= 0.45f)
            {
                // 遭遇地震/陨石/龙卷风等高动能冲击但未毙命时，真实伴生流血创伤或废墟压困
                if (!n.IsBleeding && rng.NextDouble() < 0.38)
                {
                    n.IsBleeding = true;
                    n.BleedingSeverity = 0.55f;
                    n.PushMemory(simHour, $"被【{Profile.Name}】飞溅碎片砸伤流血，急需止血包扎！", 0.93f);
                }
                else if (!n.IsTrapped && rng.NextDouble() < 0.22)
                {
                    n.IsTrapped = true;
                    n.TrappedTimerSec = 0f;
                    n.PushMemory(simHour, $"被【{Profile.Name}】震塌的碎石压住无法移动，急需同伴施救！", 0.95f);
                }
            }
        }

        // 高动能打击可摧毁范围载具
        if (Profile.KineticShock >= 0.55f)
        {
            for (int vIdx = 0; vIdx < vehicles.Count; vIdx++)
            {
                var v = vehicles[vIdx];
                if (v.IsDestroyed) continue;
                float dx = v.X - tx;
                float dz = v.Z - tz;
                if (dx * dx + dz * dz > r2 * 1.15f) continue;

                v.IsDestroyed = true;
                v.IsAbandoned = true;
                v.Fuel = 0f;
                v.CurrentSpeedMps = 0f;
                for (int p = 0; p < v.PassengerIds.Count; p++)
                {
                    int pid = v.PassengerIds[p];
                    if (pid >= 0 && pid < npcs.Count)
                    {
                        var pass = npcs[pid];
                        pass.VehicleId = null;
                        if (pass.IsAlive)
                        {
                            pass.Health -= pass.ScaleIncomingDamage(0.45f);
                            if (pass.Health <= 0f)
                                KillByDynamicAnomaly(pass, simHour, $"乘车遭遇【{Profile.Name}】冲击损毁遇难");
                        }
                    }
                }
                v.PassengerIds.Clear();
            }
        }
    }

    private void TriggerMidRunAnomalyShift(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, Random rng)
    {
        // 物理诚实原则：彻底移除“专挑 InSafeZone 幸存者定向空投毒核”的导演作弊逻辑！
        // 次生异变严格按物理扩散（从已有活跃核心随机裂变偏移）或全图均匀随机地理演化——既不偏袒安全区，也不拿追踪导弹追杀幸存者。
        float half = grid.MapSize * 0.44f;
        float sx, sz;
        if (_cores.Count > 0 && rng.NextDouble() < 0.65)
        {
            var parent = _cores[rng.Next(_cores.Count)];
            float ang = (float)(rng.NextDouble() * Math.PI * 2);
            float offset = half * (0.25f + (float)rng.NextDouble() * 0.35f);
            sx = Math.Clamp(parent.X + MathF.Cos(ang) * offset, -half, half);
            sz = Math.Clamp(parent.Z + MathF.Sin(ang) * offset, -half, half);
        }
        else
        {
            sx = (float)(rng.NextDouble() * 2 - 1) * half;
            sz = (float)(rng.NextDouble() * 2 - 1) * half;
        }

        float rad = grid.MapSize * 0.18f;
        if (_cores.Count < 5)
            _cores.Add((sx, sz, rad, 0f, 0f));

        grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.ShockRing, sx, sz, rad * 0.55f, 0.95f));
        string spot = sz <= -half * 0.62f ? "北部山地边缘"
            : (MathF.Abs(sx) <= half * 0.35f && MathF.Abs(sz) <= half * 0.35f ? "市中心附近" : "城郊街区");
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Critical,
            $"⚠️ 物理次生演变：【{Profile.Name}】在{spot}引发新的次生异变核心，灾区范围发生变化！",
            sx, sz));
    }

    private void KillByDynamicAnomaly(NPCAgent npc, float simHour, string memoryNote)
    {
        npc.Health = 0f;
        npc.CurrentAction = ActionType.Dead;
        npc.CauseOfDeath = DeathCause.DynamicAnomaly;
        npc.CustomDeathCauseLabel = string.IsNullOrWhiteSpace(Profile.DeathCauseLabel) ? Profile.Name : Profile.DeathCauseLabel;
        npc.PushMemory(simHour, memoryNote, 1.0f);
    }
}
