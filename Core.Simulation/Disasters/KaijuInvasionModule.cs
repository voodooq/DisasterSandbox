using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Traffic;
using Core.Simulation.World;

namespace Core.Simulation.Disasters;

/// <summary>
/// 全谱系怪兽入侵模块（支持单巨兽 Ⅲ 级 / 双巨兽同城 Ⅳ 级 / 指定 5 大原型）：
/// - 物理诚实联动 HazardIntensityScale（灾前破解度越高，移速/技能频率/毁伤越低，满破提前撤离）；
/// - 真实关联 V2-A 东南海湾登岸、西北岩山跃下、停机坪制空封锁、防空洞破土破坏与 2.5m 子体追猎。
/// </summary>
public sealed class KaijuInvasionModule : IDisasterModule
{
    public const int MaxActiveMinions = 10;

    public List<KaijuEntity> Kaijus { get; } = new(2);
    public List<KaijuMinionEntity> Minions { get; } = new(MaxActiveMinions);
    public List<KaijuTelemetryEvent> PendingEvents { get; } = new(16);

    public string Name { get; private set; } = "全谱系怪兽入侵";
    public bool IsActive { get; private set; }
    public float HazardIntensityScale { get; set; } = 1.0f;
    public float EstimatedCoveragePercent => _boostedCoveragePercent;
    public float SeverityWeightSum => (Kaijus.Count >= 2 ? 3.2f : 2.5f) * _intensityBoostMultiplier;
    public string CoverageSummary => Kaijus.Count >= 2
        ? $"双巨兽同城 ({string.Join(" + ", Kaijus.Select(k => k.Spec.ShortTag))})"
        : (Kaijus.Count == 1 ? $"单巨兽突袭 ({Kaijus[0].Spec.ShortTag})" : "未知巨兽");
    public string MechanicBrief => string.Join("；", Kaijus.Select(k => $"{k.Spec.DisplayName}：{k.Spec.BriefDescription}"));

    private readonly int _seed;
    private readonly bool _dualMode;
    private readonly KaijuArchetypeId? _forcedArchetype;
    private readonly KaijuArchetypeId? _forcedSecondaryArchetype;
    private float _boostedCoveragePercent = 76f;
    private float _intensityBoostMultiplier = 1.0f;
    private bool _precursorAlertSent;
    private bool _shoreBurstSent;
    private bool _reinforcementCheckedAtIgnite;
    private int _nextMinionId = 1;
    private CityLayout? _layout;
    private EvacuationHelipad? _helipad;
    private List<BuiltShelter>? _shelters;

    /// <summary>
    /// 灾前 T-12h~T-0h 外缘阴影前兆是否处于可见游弋阶段（零伤人、不破坏倒计时）
    /// </summary>
    public bool HasVisiblePrecursorShadows => !IsActive && Kaijus.Any(k => k.IsPrecursorShadow);

    public KaijuInvasionModule(
        int seed = 42,
        bool dualMode = false,
        KaijuArchetypeId? forcedArchetype = null,
        KaijuArchetypeId? forcedSecondaryArchetype = null)
    {
        _seed = seed;
        _dualMode = dualMode || forcedSecondaryArchetype.HasValue;
        _forcedArchetype = forcedArchetype;
        _forcedSecondaryArchetype = forcedSecondaryArchetype;

        BuildRoster(seed, _dualMode, forcedArchetype, forcedSecondaryArchetype);
    }

    private void BuildRoster(int seed, bool dualMode, KaijuArchetypeId? forcedArchetype, KaijuArchetypeId? forcedSecondaryArchetype)
    {
        Kaijus.Clear();
        var rng = new Random(seed ^ 0x5B2E9A1);

        if (forcedArchetype.HasValue && forcedSecondaryArchetype.HasValue && forcedArchetype.Value != forcedSecondaryArchetype.Value)
        {
            AddKaiju(0, forcedArchetype.Value);
            AddKaiju(1, forcedSecondaryArchetype.Value);
        }
        else if (dualMode && !forcedArchetype.HasValue)
        {
            // Ⅳ 级默认选用互补双兽组合（如巨蜥+翼皇、钻地兽+翼皇），杜绝同质拼盘
            var pair = KaijuArchetypeSpec.ComplementaryDualPairs[rng.Next(KaijuArchetypeSpec.ComplementaryDualPairs.Length)];
            AddKaiju(0, pair.Primary);
            AddKaiju(1, pair.Secondary);
        }
        else
        {
            KaijuArchetypeId aid = forcedArchetype ?? (KaijuArchetypeId)rng.Next(KaijuArchetypeSpec.All.Count);
            AddKaiju(0, aid);
        }

        RefreshModuleTitleAndCoverage();
    }

    private void AddKaiju(int id, KaijuArchetypeId aid)
    {
        var spec = KaijuArchetypeSpec.Get(aid);
        Kaijus.Add(new KaijuEntity
        {
            Id = id,
            ArchetypeId = aid,
            Spec = spec,
            AbilityCooldownSec = 4.5f + id * 2.5f
        });
    }

    private void RefreshModuleTitleAndCoverage()
    {
        Name = Kaijus.Count >= 2
            ? $"双巨兽入侵·{Kaijus[0].Spec.ShortTag}+{Kaijus[1].Spec.ShortTag}"
            : $"怪兽入侵·{Kaijus[0].Spec.DisplayName}";
        _boostedCoveragePercent = Kaijus.Count >= 2 ? 92f : 78f;
    }

    /// <summary>
    /// Ⅳ 级灾爆时刻若破局进度 &lt; 50% 且当前仅单兽，动态召唤互补第二只巨兽形成双兽压境；
    /// 破局 &gt;= 50% 则成功压制增援，仅保留单兽。
    /// </summary>
    public bool TrySpawnComplementaryReinforcement(float preDisasterProgress01, float halfSize, float simHour)
    {
        if (_reinforcementCheckedAtIgnite) return false;
        _reinforcementCheckedAtIgnite = true;
        if (Kaijus.Count >= 2 || preDisasterProgress01 >= 0.50f || _forcedArchetype.HasValue)
            return false;

        var primary = Kaijus[0].ArchetypeId;
        KaijuArchetypeId partner = primary switch
        {
            KaijuArchetypeId.BreathTitan => KaijuArchetypeId.SkySovereign,
            KaijuArchetypeId.SubterraneanWorm => KaijuArchetypeId.SkySovereign,
            KaijuArchetypeId.SkySovereign => KaijuArchetypeId.BreathTitan,
            KaijuArchetypeId.ApexBrawler => KaijuArchetypeId.BroodMatriarch,
            _ => KaijuArchetypeId.ApexBrawler
        };
        AddKaiju(1, partner);
        var second = Kaijus[1];
        second.State = KaijuBehaviorState.Approaching;
        PlaceInitialSpawnPose(second, halfSize);
        second.ActiveWarningText = $"{second.Spec.ShortTag}增援";
        RefreshModuleTitleAndCoverage();

        PendingEvents.Add(new KaijuTelemetryEvent(
            KaijuEventKind.Spawn, second.Id, second.Spec.DisplayName,
            $"因灾前破局不足50%({preDisasterProgress01 * 100f:F0}%)，互补增援突入({second.X:F0},{second.Z:F0})",
            second.X, second.Z, IsCritical: true));
        return true;
    }

    /// <summary>
    /// P3 蓝方高额「高频干扰弹」：打断全部活跃巨兽当前蓄力并压制移速（零秒杀）
    /// </summary>
    public int ApplyJammerSuppression(float durationSec = 12.0f)
    {
        int affected = 0;
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (k.IsRetreating || k.HasCompletedRetreat || k.IsAwaitingStaggeredOnset) continue;
            if (k.State == KaijuBehaviorState.Charging || k.ChargeProgress > 0.01f)
            {
                k.State = KaijuBehaviorState.Patrolling;
                k.ChargeProgress = 0f;
                k.ChargeElapsedHours = 0f;
            }
            k.SuppressRemainingSec = MathF.Max(k.SuppressRemainingSec, durationSec);
            k.ActiveWarningText = $"干扰压制({durationSec:F0}s)";
            affected++;
        }
        if (affected > 0)
        {
            var first = Kaijus.FirstOrDefault(x => !x.IsRetreating && !x.HasCompletedRetreat && !x.IsAwaitingStaggeredOnset) ?? Kaijus[0];
            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Ability, first.Id, first.Spec.DisplayName,
                $"遭高频干扰弹压制：打断蓄力并减速{durationSec:F0}s", first.X, first.Z, IsCritical: true));
        }
        return affected;
    }

    /// <summary>
    /// P3 红方高额「生物信息素狂化」：清零技能冷却立即发起强袭（零秒杀，严守全局冷却与单局封顶）
    /// </summary>
    public int TriggerPheromoneFrenzy()
    {
        int affected = 0;
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (k.IsRetreating || k.HasCompletedRetreat || k.IsAwaitingStaggeredOnset) continue;
            k.AbilityCooldownSec = 0f;
            k.RoarFlashTimerSec = 2.6f;
            k.ActiveWarningText = "信息素狂化强袭!";
            affected++;
        }
        if (affected > 0)
        {
            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Ability, Kaijus[0].Id, Kaijus[0].Spec.DisplayName,
                "受生物信息素狂化影响：技能冷却清零发起强袭", Kaijus[0].X, Kaijus[0].Z, IsCritical: true));
        }
        return affected;
    }

    public void ApplyIntensityBoost(float coveragePercent, float intensityMultiplier)
    {
        _boostedCoveragePercent = Math.Clamp(coveragePercent, 55f, 96f);
        _intensityBoostMultiplier = Math.Clamp(intensityMultiplier, 1.0f, 1.75f);
    }

    /// <summary>
    /// 由 SimulationEngine 注入当前地形、停机坪与防空洞引用（保持 IDisasterModule 接口签名不变）
    /// </summary>
    public void BindWorldContext(CityLayout layout, EvacuationHelipad helipad, List<BuiltShelter> shelters)
    {
        _layout = layout;
        _helipad = helipad;
        _shelters = shelters;
    }

    /// <summary>
    /// 检查指定停机坪上空是否正被灾厄翼皇实施制空封锁
    /// </summary>
    public bool IsHelipadAirspaceBlockaded(float helipadX, float helipadZ)
    {
        if (!IsActive) return false;
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (k.IsRetreating || k.HasCompletedRetreat || k.IsAwaitingStaggeredOnset || k.ArchetypeId != KaijuArchetypeId.SkySovereign) continue;
            float dx = k.X - helipadX;
            float dz = k.Z - helipadZ;
            if (k.IsBlockingHelipad || (dx * dx + dz * dz <= 58f * 58f))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 灾前全部线索破解大捷时提前击退全部巨兽，触发退潮/飞离演出
    /// </summary>
    public void TriggerRetreat()
    {
        float half = _layout?.HalfSize ?? 290f;
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (k.IsRetreating) continue;
            k.IsRetreating = true;
            k.State = KaijuBehaviorState.Retreating;
            k.BreathBeamActive = false;
            k.IsBlockingHelipad = false;
            k.ChargeProgress = 0f;
            k.ActiveWarningText = $"{k.Spec.ShortTag}撤退中";
            // 朝外海/地图边缘撤离
            k.TargetX = k.ArchetypeId == KaijuArchetypeId.ApexBrawler ? -half * 1.15f : half * 1.15f;
            k.TargetZ = k.ArchetypeId == KaijuArchetypeId.ApexBrawler ? -half * 1.15f : half * 1.15f;
            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Retreat, k.Id, k.Spec.DisplayName,
                "灾前化解协议启动，巨兽被击退撤离", k.X, k.Z, IsCritical: true));
        }
        Minions.Clear();
    }

    /// <summary>
    /// 为 AI 单行 user JSON 注入紧凑怪兽威胁感知（仅走 user JSON，严禁改静态 System Prompt！）
    /// </summary>
    public string? BuildCompactThreatBriefForAi(NPCAgent me)
    {
        if (Kaijus.Count == 0) return null;
        var parts = new List<string>(Kaijus.Count);
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (k.HasCompletedRetreat || k.IsAwaitingStaggeredOnset) continue;
            float dx = k.X - me.X;
            float dz = k.Z - me.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            string dir = MathF.Abs(dx) >= MathF.Abs(dz) ? (dx > 0 ? "东" : "西") : (dz > 0 ? "南" : "北");
            string st = k.IsRetreating ? "撤退中"
                : k.BreathBeamActive ? "吐息喷射!"
                : k.ChargeProgress > 0.25f ? $"蓄力{(k.ChargeProgress * 100f):F0}%"
                : k.State == KaijuBehaviorState.Burrowing ? "地下潜行"
                : k.IsBlockingHelipad ? "封锁停机坪"
                : "推进中";
            parts.Add($"{k.Spec.ShortTag}({dir}{dist:F0}m·{st})");
        }
        return parts.Count > 0 ? string.Join(" / ", parts) : null;
    }

    public void OnPrecursorTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float remainingHours, float simHour)
    {
        if (remainingHours > 12f) return;

        float half = grid.MapSize * 0.5f;
        float progress = Math.Clamp((12f - remainingHours) / 12f, 0f, 1f);

        // 灾前外围「阴影前兆」（T-12h -> T-0h）：零伤人、不毁车/路，仅在沙盘外缘游弋制造强视觉悬念
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            k.IsPrecursorShadow = true;
            float phase = simHour * 1.4f + i * 2.1f;

            switch (k.ArchetypeId)
            {
                case KaijuArchetypeId.BreathTitan:
                    // 东南树脂海湾深水边缘浮露背刺缓缓游弋
                    k.X = half * (0.86f - progress * 0.08f) + MathF.Cos(phase) * 18f;
                    k.Z = half * (0.86f - progress * 0.08f) + MathF.Sin(phase) * 18f;
                    k.IsInWater = true;
                    k.YOffsetMeters = -36f + progress * 16f;
                    k.HeadingX = -MathF.Sin(phase);
                    k.HeadingZ = MathF.Cos(phase);
                    k.ActiveWarningText = "海湾巨影游弋";
                    break;
                case KaijuArchetypeId.ApexBrawler:
                    // 西北岩山崖顶盘踞并周期咆哮（零伤人）
                    k.X = -half * 0.84f + MathF.Sin(phase * 0.5f) * 8f;
                    k.Z = -half * 0.80f;
                    k.IsInWater = false;
                    k.YOffsetMeters = 0f;
                    k.HeadingX = 0.707f;
                    k.HeadingZ = 0.707f;
                    k.RoarFlashTimerSec = (MathF.Sin(simHour * 6f) > 0.75f) ? 1.0f : 0f;
                    k.ActiveWarningText = "崖顶阴影咆哮";
                    break;
                case KaijuArchetypeId.SkySovereign:
                    // 外圈高空大半径盘旋投影
                    float orbitR = half * 0.82f;
                    k.X = MathF.Cos(phase * 0.9f) * orbitR;
                    k.Z = MathF.Sin(phase * 0.9f) * orbitR;
                    k.YOffsetMeters = 68f;
                    k.HeadingX = -MathF.Sin(phase * 0.9f);
                    k.HeadingZ = MathF.Cos(phase * 0.9f);
                    k.ActiveWarningText = "高空翼影盘旋";
                    break;
                case KaijuArchetypeId.SubterraneanWorm:
                    // 南郊外缘土浪隆起移动预警（零破土伤人）
                    k.State = KaijuBehaviorState.Burrowing;
                    k.X = MathF.Sin(phase * 0.7f) * half * 0.42f;
                    k.Z = half * 0.76f;
                    k.YOffsetMeters = -20f;
                    k.HeadingX = MathF.Cos(phase * 0.7f);
                    k.HeadingZ = 0f;
                    k.ActiveWarningText = "地脉土浪异动";
                    break;
                case KaijuArchetypeId.BroodMatriarch:
                    // 西郊林缘外侧潜伏游弋（零毒雾伤害）
                    k.X = -half * 0.82f;
                    k.Z = (_layout?.UrbanCenterZ ?? 20f) + MathF.Sin(phase * 0.6f) * 40f;
                    k.YOffsetMeters = 0f;
                    k.HeadingX = 1f;
                    k.HeadingZ = 0f;
                    k.ActiveWarningText = "林缘暗影潜伏";
                    break;
            }
        }

        if (!_precursorAlertSent)
        {
            _precursorAlertSent = true;
            for (int i = 0; i < npcs.Count; i++)
            {
                if (npcs[i].Role is AgentRole.Engineer or AgentRole.Police || i < 4)
                    BeliefPropagator.ApplyMessage(npcs[i], InfoSourceType.DirectWitness, 0.72f, simHour);
            }
            string names = string.Join("、", Kaijus.Select(k => k.Spec.DisplayName));
            grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Warning,
                $"外围阴影前兆：海床与崖顶发现巨型轮廓游弋，疑似【{names}】正在逼近城市（T-{remainingHours:F1}h）！",
                Kaijus[0].X, Kaijus[0].Z));
            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Ability, Kaijus[0].Id, Kaijus[0].Spec.DisplayName,
                $"外围阴影前兆浮现（T-{remainingHours:F1}h）", Kaijus[0].X, Kaijus[0].Z, IsCritical: false));
        }
    }

    /// <summary>
    /// 释放 Ⅳ 级双兽错峰二连演出中等待的第 2 只巨兽（18~22s 后正式突入战场）
    /// </summary>
    public KaijuEntity? ReleaseStaggeredSecondKaiju(float halfSize, float simHour)
    {
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (!k.IsAwaitingStaggeredOnset) continue;
            k.IsAwaitingStaggeredOnset = false;
            k.State = KaijuBehaviorState.Approaching;
            PlaceInitialSpawnPose(k, halfSize);
            k.ActiveWarningText = $"{k.Spec.ShortTag}二连降临";
            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Spawn, k.Id, k.Spec.DisplayName,
                $"错峰二连突入({k.X:F0},{k.Z:F0})", k.X, k.Z, IsCritical: true));
            return k;
        }
        return null;
    }

    public void OnIgnite(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float simHour)
    {
        if (IsActive) return;
        IsActive = true;

        float half = grid.MapSize * 0.5f;
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            k.IsPrecursorShadow = false;
            if (i >= 1)
            {
                // Ⅳ 级双兽第 2 只等待 18-22s 错峰二连演出（暂隐且零伤人）
                k.IsAwaitingStaggeredOnset = true;
                k.ActiveWarningText = string.Empty;
                continue;
            }
            k.IsAwaitingStaggeredOnset = false;
            k.State = KaijuBehaviorState.Approaching;
            PlaceInitialSpawnPose(k, half);
            k.ActiveWarningText = k.ArchetypeId == KaijuArchetypeId.BreathTitan ? "巨蜥破水登岸" : $"{k.Spec.ShortTag}降临";

            if (k.ArchetypeId == KaijuArchetypeId.BroodMatriarch)
            {
                // 母巢兽登场即向四周弧线散射 5 只 2.5m 速攻子体
                int scatterCount = Math.Min(5, MaxActiveMinions - Minions.Count);
                for (int m = 0; m < scatterCount; m++)
                {
                    float ang = (float)(m / (double)Math.Max(1, scatterCount) * Math.PI * 2.0);
                    Minions.Add(new KaijuMinionEntity
                    {
                        Id = _nextMinionId++,
                        ParentKaijuId = k.Id,
                        X = k.X + MathF.Cos(ang) * 14f,
                        Z = k.Z + MathF.Sin(ang) * 14f,
                        HeadingX = MathF.Cos(ang),
                        HeadingZ = MathF.Sin(ang),
                        ScaleHeightMeters = 2.5f
                    });
                }
            }

            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Spawn, k.Id, k.Spec.DisplayName,
                $"于({k.X:F0},{k.Z:F0})突入城市", k.X, k.Z, IsCritical: true));
            grid.PendingVfxEvents.Add(new DisasterVfxEvent(
                k.ArchetypeId == KaijuArchetypeId.BreathTitan ? DisasterVfxType.ShockRing : DisasterVfxType.BombExplosion,
                k.X, k.Z, 28f, 1.0f));
        }

        string headline = $"巨兽灾变爆发：【{string.Join(" + ", Kaijus.Select(k => k.Spec.DisplayName))}】正在逼近核心城区！";
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Critical, headline, Kaijus[0].X, Kaijus[0].Z));

        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive) continue;
            BeliefPropagator.ApplyMessage(n, InfoSourceType.DirectWitness, 1.0f, simHour);
            n.Panic = Math.Clamp(n.Panic + 0.45f, 0f, 1f);
            n.PushMemory(simHour, $"亲眼目睹巨型怪兽【{Kaijus[0].Spec.DisplayName}】压境！", 1.0f);
        }
    }

    private void PlaceInitialSpawnPose(KaijuEntity k, float half)
    {
        switch (k.ArchetypeId)
        {
            case KaijuArchetypeId.BreathTitan:
                // 东南树脂海湾深水破水登岸
                k.X = half * 0.78f;
                k.Z = half * 0.78f;
                k.YOffsetMeters = -3.0f;
                k.IsInWater = true;
                k.HeadingX = -0.707f;
                k.HeadingZ = -0.707f;
                k.TargetX = 0f;
                k.TargetZ = _layout?.UrbanCenterZ ?? 20f;
                break;
            case KaijuArchetypeId.ApexBrawler:
                // 西北岩山跃下
                k.X = -half * 0.76f;
                k.Z = -half * 0.72f;
                k.YOffsetMeters = 0f;
                k.HeadingX = 0.707f;
                k.HeadingZ = 0.707f;
                k.TargetX = _layout?.HospitalPoint.X ?? -60f;
                k.TargetZ = _layout?.HospitalPoint.Z ?? 20f;
                break;
            case KaijuArchetypeId.SkySovereign:
                // 东北高空巡航直指停机坪与中心区
                k.X = half * 0.65f;
                k.Z = -half * 0.65f;
                k.YOffsetMeters = 52f;
                k.TargetX = _helipad?.X ?? half * 0.62f;
                k.TargetZ = _helipad?.Z ?? -half * 0.25f;
                break;
            case KaijuArchetypeId.SubterraneanWorm:
                // 地下潜行起点（南郊外缘）
                k.X = 0f;
                k.Z = half * 0.62f;
                k.YOffsetMeters = -18f;
                k.State = KaijuBehaviorState.Burrowing;
                k.TargetX = _layout?.CenterSquarePoint.X ?? 0f;
                k.TargetZ = _layout?.CenterSquarePoint.Z ?? 40f;
                break;
            case KaijuArchetypeId.BroodMatriarch:
                // 西郊空地现身
                k.X = -half * 0.68f;
                k.Z = _layout?.UrbanCenterZ ?? 40f;
                k.YOffsetMeters = 0f;
                k.TargetX = _layout?.LibraryPoint.X ?? 0f;
                k.TargetZ = _layout?.LibraryPoint.Z ?? 40f;
                break;
        }
    }

    public void OnGridTick(WorldGridState grid, float dtSec)
    {
        if (!IsActive || dtSec <= 0f) return;
        float scale = Math.Clamp(HazardIntensityScale, 0.45f, 1.0f);

        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (k.HasCompletedRetreat || k.IsAwaitingStaggeredOnset) continue;
            if (k.BreathBeamTimerSec > 0f)
            {
                k.BreathBeamTimerSec = MathF.Max(0f, k.BreathBeamTimerSec - dtSec);
                if (k.BreathBeamTimerSec <= 0f) k.BreathBeamActive = false;
            }
            if (k.RoarFlashTimerSec > 0f)
                k.RoarFlashTimerSec = MathF.Max(0f, k.RoarFlashTimerSec - dtSec);

            // 母巢兽本体持续向外扩散局部毒雾
            if (!k.IsRetreating && k.ArchetypeId == KaijuArchetypeId.BroodMatriarch)
            {
                int idx = grid.ToCellIndex(k.X, k.Z);
                grid.PathogenDensity[idx] = MathF.Min(1f, grid.PathogenDensity[idx] + 0.08f * scale * dtSec);
                grid.AnomalyHazard[idx] = MathF.Min(1f, grid.AnomalyHazard[idx] + 0.07f * scale * dtSec);
            }
        }
    }

    public void OnRoadImpact(WorldGridState grid, RoadGraph roadGraph, float dtSec)
    {
        if (!IsActive) return;
        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (k.IsRetreating || k.HasCompletedRetreat || k.IsAwaitingStaggeredOnset) continue;
            if (k.ArchetypeId != KaijuArchetypeId.BreathTitan && k.ArchetypeId != KaijuArchetypeId.ApexBrawler) continue;

            float r2 = (k.Spec.CollisionRadiusMeters + 6f) * (k.Spec.CollisionRadiusMeters + 6f);
            for (int e = 0; e < roadGraph.Edges.Count; e++)
            {
                var edge = roadGraph.Edges[e];
                if (edge.Integrity <= 0.1f) continue;
                var na = roadGraph.Nodes[edge.FromNodeId];
                var nb = roadGraph.Nodes[edge.ToNodeId];
                float mx = (na.X + nb.X) * 0.5f;
                float mz = (na.Z + nb.Z) * 0.5f;
                float dx = mx - k.X;
                float dz = mz - k.Z;
                if (dx * dx + dz * dz <= r2)
                {
                    edge.Integrity = MathF.Max(0f, edge.Integrity - 0.12f * dtSec);
                    edge.Blockage = MathF.Min(0.95f, edge.Blockage + 0.08f * dtSec);
                }
            }
        }
    }

    public void OnEntityTick(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float dtSec, float simHour, Random rng)
    {
        if (!IsActive || dtSec <= 0f) return;

        float scale = Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * _intensityBoostMultiplier;
        float half = grid.MapSize * 0.5f;

        for (int i = 0; i < Kaijus.Count; i++)
        {
            var k = Kaijus[i];
            if (k.HasCompletedRetreat || k.IsAwaitingStaggeredOnset) continue;

            if (k.IsRetreating)
            {
                MoveToward(k, k.TargetX, k.TargetZ, k.Spec.BaseSpeedMps * 1.45f, dtSec);
                if (MathF.Abs(k.X) > half * 1.08f || MathF.Abs(k.Z) > half * 1.08f)
                    k.HasCompletedRetreat = true;
                continue;
            }

            float suppressMul = 1.0f;
            if (k.SuppressRemainingSec > 0f)
            {
                k.SuppressRemainingSec = MathF.Max(0f, k.SuppressRemainingSec - dtSec);
                suppressMul = 0.55f;
                if (k.SuppressRemainingSec <= 0f && k.ActiveWarningText.StartsWith("干扰压制", StringComparison.Ordinal))
                    k.ActiveWarningText = string.Empty;
            }
            float moveSpeed = k.Spec.BaseSpeedMps * (0.65f + 0.35f * Math.Clamp(HazardIntensityScale, 0.45f, 1.0f)) * suppressMul;
            k.AbilityCooldownSec = MathF.Max(0f, k.AbilityCooldownSec - dtSec * Math.Clamp(HazardIntensityScale, 0.45f, 1.0f) * suppressMul);

            switch (k.ArchetypeId)
            {
                case KaijuArchetypeId.BreathTitan:
                    TickBreathTitan(k, grid, npcs, vehicles, moveSpeed, scale, dtSec, simHour, rng);
                    break;
                case KaijuArchetypeId.ApexBrawler:
                    TickApexBrawler(k, grid, npcs, vehicles, moveSpeed, scale, dtSec, simHour, rng);
                    break;
                case KaijuArchetypeId.SkySovereign:
                    TickSkySovereign(k, grid, npcs, moveSpeed, scale, dtSec, simHour, rng);
                    break;
                case KaijuArchetypeId.SubterraneanWorm:
                    TickSubterraneanWorm(k, grid, npcs, moveSpeed, scale, dtSec, simHour, rng);
                    break;
                case KaijuArchetypeId.BroodMatriarch:
                    TickBroodMatriarch(k, grid, npcs, moveSpeed, scale, dtSec, simHour, rng);
                    break;
            }
        }

        TickMinions(grid, npcs, scale, dtSec, simHour);
    }

    private void TickBreathTitan(KaijuEntity k, WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float speed, float scale, float dtSec, float simHour, Random rng)
    {
        bool inWaterNow = _layout != null ? _layout.IsInDeepWater(k.X, k.Z) : (k.X + k.Z > grid.MapSize * 0.62f);
        k.IsInWater = inWaterNow;
        if (inWaterNow)
        {
            k.YOffsetMeters = -1.6f;
        }
        else
        {
            k.YOffsetMeters = MathF.Min(0f, k.YOffsetMeters + dtSec * 3.0f);
            if (!k.HasEnteredShore)
            {
                k.HasEnteredShore = true;
                k.ActiveWarningText = "巨蜥登岸";
                if (!_shoreBurstSent)
                {
                    _shoreBurstSent = true;
                    PendingEvents.Add(new KaijuTelemetryEvent(
                        KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
                        "突破东南海湾踏上沙滩，开始沿主干道推进", k.X, k.Z, IsCritical: true));
                    grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.ShockRing, k.X, k.Z, 26f, 0.9f));
                }
            }
        }

        if (k.State == KaijuBehaviorState.Charging)
        {
            k.ChargeElapsedHours += dtSec * (1f / 15f);
            k.ChargeProgress = Math.Clamp(k.ChargeElapsedHours / MathF.Max(0.2f, k.Spec.ChargeHoursRequired), 0f, 1f);
            k.ActiveWarningText = $"核能吐息蓄力 {(k.ChargeProgress * 100f):F0}%";
            if (k.ChargeProgress >= 1f)
            {
                FireAtomicBreath(k, grid, npcs, vehicles, scale, simHour);
                k.State = KaijuBehaviorState.Patrolling;
                k.ChargeProgress = 0f;
                k.ChargeElapsedHours = 0f;
                k.AbilityCooldownSec = k.Spec.AbilityCooldownSec;
                k.ActiveWarningText = string.Empty;
            }
            return;
        }

        float dist = MoveToward(k, k.TargetX, k.TargetZ, speed, dtSec);
        if (dist < 18f)
            PickNextUrbanTarget(k, grid, npcs, rng);

        // 踏步毁车伤人 + 周期震地弹坑
        k.StompAccumSec += dtSec;
        if (k.StompAccumSec >= 1.8f && !inWaterNow)
        {
            k.StompAccumSec = 0f;
            DamageNearbyVehiclesAndPeople(k, k.Spec.CollisionRadiusMeters + 3f, 0.14f * scale, vehicles, npcs, simHour, k.Spec.DeathCauseLabel);
            grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.ShockRing, k.X, k.Z, 16f, 0.65f));
        }

        if (k.AbilityCooldownSec <= 0f && !inWaterNow)
        {
            k.State = KaijuBehaviorState.Charging;
            k.ChargeElapsedHours = 0f;
            k.ChargeProgress = 0.05f;
            k.RoarFlashTimerSec = 2.0f;
            k.ActiveWarningText = "核能吐息蓄力";
            // 对准最近活人簇或中心区
            var (tx, tz) = FindDensestLivingCluster(npcs, grid.MapSize * 0.5f, k.TargetX, k.TargetZ);
            float dx = tx - k.X;
            float dz = tz - k.Z;
            float dl = MathF.Sqrt(dx * dx + dz * dz);
            if (dl > 1f) { k.HeadingX = dx / dl; k.HeadingZ = dz / dl; }
            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
                "核能吐息开始蓄力", k.X, k.Z, IsCritical: true));
        }
    }

    private void FireAtomicBreath(KaijuEntity k, WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float scale, float simHour)
    {
        float half = grid.MapSize * 0.48f;
        const float beamLen = 190f;
        k.BreathEndX = Math.Clamp(k.X + k.HeadingX * beamLen, -half, half);
        k.BreathEndZ = Math.Clamp(k.Z + k.HeadingZ * beamLen, -half, half);
        k.BreathBeamActive = true;
        k.BreathBeamTimerSec = 2.8f;
        k.RoarFlashTimerSec = 2.8f;

        for (int s = 1; s <= 7; s++)
        {
            float t = s / 7f;
            float bx = k.X + (k.BreathEndX - k.X) * t;
            float bz = k.Z + (k.BreathEndZ - k.Z) * t;
            int idx = grid.ToCellIndex(bx, bz);
            grid.FireIntensity[idx] = MathF.Min(1f, MathF.Max(grid.FireIntensity[idx], 0.85f * Math.Clamp(scale, 0.45f, 1.0f)));
            grid.SmokeDensity[idx] = MathF.Min(1f, grid.SmokeDensity[idx] + 0.55f);
            if (s % 2 == 0)
                grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, bx, bz, 22f, 1.0f));
        }

        // 射线沿线真实灼伤
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive || n.HasEscapedRegion || n.ShelteredInId.HasValue) continue;
            if (PointToSegmentDistSq(n.X, n.Z, k.X, k.Z, k.BreathEndX, k.BreathEndZ) <= 16f * 16f)
                ApplyKaijuDamage(n, 0.42f * scale, simHour, k.Spec.DeathCauseLabel);
        }
        for (int i = 0; i < vehicles.Count; i++)
        {
            var v = vehicles[i];
            if (v.IsDestroyed) continue;
            if (PointToSegmentDistSq(v.X, v.Z, k.X, k.Z, k.BreathEndX, k.BreathEndZ) <= 14f * 14f)
                DestroyVehicleAndEjectPassengers(v, npcs, simHour, k.Spec.DeathCauseLabel);
        }

        PendingEvents.Add(new KaijuTelemetryEvent(
            KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
            "释放直线核能吐息点燃街区", k.BreathEndX, k.BreathEndZ, IsCritical: true));
    }

    private void TickApexBrawler(KaijuEntity k, WorldGridState grid, IReadOnlyList<NPCAgent> npcs, IReadOnlyList<VehicleAgent> vehicles, float speed, float scale, float dtSec, float simHour, Random rng)
    {
        if (k.IsLeaping)
        {
            k.LeapProgress += dtSec * 0.55f;
            float t = Math.Clamp(k.LeapProgress, 0f, 1f);
            k.X = k.LeapStartX + (k.TargetX - k.LeapStartX) * t;
            k.Z = k.LeapStartZ + (k.TargetZ - k.LeapStartZ) * t;
            k.YOffsetMeters = MathF.Sin(t * MathF.PI) * 34f;
            if (t >= 1f)
            {
                k.IsLeaping = false;
                k.YOffsetMeters = 0f;
                k.State = KaijuBehaviorState.Attacking;
                k.StateTimerSec = 1.6f;
                grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.ShockRing, k.X, k.Z, 28f, 1.0f));
                DamageNearbyVehiclesAndPeople(k, 22f, 0.28f * scale, vehicles, npcs, simHour, k.Spec.DeathCauseLabel);
                DamageNearbyShelters(k.X, k.Z, 26f, 0.26f * scale);
            }
            return;
        }

        float dist = MoveToward(k, k.TargetX, k.TargetZ, speed, dtSec);
        if (dist < 16f)
            PickNextUrbanTarget(k, grid, npcs, rng);

        if (k.AbilityCooldownSec <= 0f)
        {
            k.AbilityCooldownSec = k.Spec.AbilityCooldownSec;
            k.RoarFlashTimerSec = 1.8f;
            if (rng.NextDouble() < 0.55)
            {
                // 抛掷巨石/废车砸向密集人群或掩体（复用 MeteorImpact 白烟弧线弹道！）
                var (tx, tz) = FindDensestLivingCluster(npcs, grid.MapSize * 0.5f, k.TargetX, k.TargetZ);
                grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.MeteorImpact, tx, tz, 20f, 0.9f));
                k.ActiveWarningText = "巨猿抛石轰击";
                PendingEvents.Add(new KaijuTelemetryEvent(
                    KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
                    $"抛掷巨石轰击({tx:F0},{tz:F0})", tx, tz, IsCritical: false));
                DamageNearbyShelters(tx, tz, 24f, 0.20f * scale);
            }
            else
            {
                // 跨街区高空跳跃砸地（无视堵车）
                var (tx, tz) = FindDensestLivingCluster(npcs, grid.MapSize * 0.5f, k.TargetX, k.TargetZ);
                k.LeapStartX = k.X;
                k.LeapStartZ = k.Z;
                k.TargetX = tx;
                k.TargetZ = tz;
                k.LeapProgress = 0f;
                k.IsLeaping = true;
                k.ActiveWarningText = "巨猿跨街跳跃";
                PendingEvents.Add(new KaijuTelemetryEvent(
                    KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
                    $"跃向({tx:F0},{tz:F0})砸地", tx, tz, IsCritical: false));
            }
        }
        else if (k.StateTimerSec > 0f)
        {
            k.StateTimerSec -= dtSec;
            if (k.StateTimerSec <= 0f)
            {
                k.State = KaijuBehaviorState.Patrolling;
                k.ActiveWarningText = string.Empty;
            }
        }
    }

    private void TickSkySovereign(KaijuEntity k, WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float speed, float scale, float dtSec, float simHour, Random rng)
    {
        float padX = _helipad?.X ?? grid.MapSize * 0.30f;
        float padZ = _helipad?.Z ?? -grid.MapSize * 0.14f;
        k.YOffsetMeters = 44f + MathF.Sin(simHour * 8f + k.Id) * 6f;

        // 周期前往东北停机坪盘旋封锁
        float distPad = MathF.Sqrt((k.X - padX) * (k.X - padX) + (k.Z - padZ) * (k.Z - padZ));
        if (k.State == KaijuBehaviorState.BlockadingHelipad || (_helipad != null && _helipad.IsOperational && distPad <= 60f))
        {
            k.IsBlockingHelipad = true;
            k.State = KaijuBehaviorState.BlockadingHelipad;
            k.ActiveWarningText = "停机坪禁飞";
            float orbitAng = simHour * 14f + k.Id;
            k.TargetX = padX + MathF.Cos(orbitAng) * 28f;
            k.TargetZ = padZ + MathF.Sin(orbitAng) * 28f;
            MoveToward(k, k.TargetX, k.TargetZ, speed, dtSec);
            k.StateTimerSec += dtSec;

            if (k.StateTimerSec >= 18f)
            {
                k.StateTimerSec = 0f;
                k.IsBlockingHelipad = false;
                k.State = KaijuBehaviorState.Patrolling;
                k.ActiveWarningText = string.Empty;
                PickNextUrbanTarget(k, grid, npcs, rng);
            }
        }
        else
        {
            k.IsBlockingHelipad = false;
            float d = MoveToward(k, k.TargetX, k.TargetZ, speed, dtSec);
            if (d < 20f)
            {
                if (rng.NextDouble() < 0.45 && _helipad != null && _helipad.IsOperational)
                {
                    k.TargetX = padX;
                    k.TargetZ = padZ;
                    k.State = KaijuBehaviorState.BlockadingHelipad;
                    k.StateTimerSec = 0f;
                    k.ActiveWarningText = "停机坪禁飞";
                    PendingEvents.Add(new KaijuTelemetryEvent(
                        KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
                        "盘旋封锁东北停机坪制空权", padX, padZ, IsCritical: true));
                }
                else
                {
                    PickNextUrbanTarget(k, grid, npcs, rng);
                }
            }
        }

        if (k.AbilityCooldownSec <= 0f)
        {
            k.AbilityCooldownSec = k.Spec.AbilityCooldownSec;
            k.RoarFlashTimerSec = 1.6f;
            // 低空俯冲掀起狂风冲击波并助推火势
            int idx = grid.ToCellIndex(k.X, k.Z);
            if (grid.FireIntensity[idx] > 0.05f)
                grid.FireIntensity[idx] = MathF.Min(1f, grid.FireIntensity[idx] + 0.30f * scale);
            grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.ShockRing, k.X, k.Z, 26f, 0.85f));
            grid.SetWind(k.HeadingX, k.HeadingZ, Math.Clamp(16f * scale, 10f, 24f));
            for (int i = 0; i < npcs.Count; i++)
            {
                var n = npcs[i];
                if (!n.IsAlive || n.HasEscapedRegion || n.ShelteredInId.HasValue) continue;
                float dx = n.X - k.X;
                float dz = n.Z - k.Z;
                if (dx * dx + dz * dz <= 24f * 24f)
                    ApplyKaijuDamage(n, 0.16f * scale, simHour, k.Spec.DeathCauseLabel);
            }
            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
                "低空俯冲掀起狂风冲击波助推火势", k.X, k.Z, IsCritical: false));
        }
    }

    private void TickSubterraneanWorm(KaijuEntity k, WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float speed, float scale, float dtSec, float simHour, Random rng)
    {
        if (k.State == KaijuBehaviorState.Burrowing)
        {
            k.YOffsetMeters = -20f;
            k.ActiveWarningText = "地下潜行·破土预警";
            float dist = MoveToward(k, k.TargetX, k.TargetZ, speed * 1.15f, dtSec);
            k.StompAccumSec += dtSec;
            if (k.StompAccumSec >= 2.2f)
            {
                k.StompAccumSec = 0f;
                grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.ShockRing, k.X, k.Z, 12f, 0.45f));
            }
            if (dist < 14f || k.AbilityCooldownSec <= 0f)
            {
                k.State = KaijuBehaviorState.Surfacing;
                k.StateTimerSec = 5.5f;
                k.YOffsetMeters = 0f;
                k.RoarFlashTimerSec = 2.0f;
                k.ActiveWarningText = "钻地兽破土!";
                grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.ShockRing, k.X, k.Z, 30f, 1.0f));
                grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, k.X, k.Z, 22f, 0.85f));
                // 破土专克龟缩防空洞与关键据点
                DamageNearbyShelters(k.X, k.Z, 34f, 0.45f * scale);
                for (int i = 0; i < npcs.Count; i++)
                {
                    var n = npcs[i];
                    if (!n.IsAlive || n.HasEscapedRegion) continue;
                    float dx = n.X - k.X;
                    float dz = n.Z - k.Z;
                    if (dx * dx + dz * dz <= 22f * 22f)
                        ApplyKaijuDamage(n, 0.25f * scale, simHour, k.Spec.DeathCauseLabel);
                }
                PendingEvents.Add(new KaijuTelemetryEvent(
                    KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
                    $"定点破土冲击掩体({k.X:F0},{k.Z:F0})", k.X, k.Z, IsCritical: true));
            }
            return;
        }

        // Surfacing 地上停留后再次下潜锁定防空洞/据点
        k.StateTimerSec -= dtSec;
        if (k.StateTimerSec <= 0f)
        {
            k.State = KaijuBehaviorState.Burrowing;
            k.YOffsetMeters = -20f;
            k.AbilityCooldownSec = k.Spec.AbilityCooldownSec;
            if (_shelters != null)
            {
                var opShelter = _shelters.FirstOrDefault(s => s.IsOperational);
                if (opShelter != null)
                {
                    k.TargetX = opShelter.X;
                    k.TargetZ = opShelter.Z;
                    return;
                }
            }
            PickNextUrbanTarget(k, grid, npcs, rng);
        }
    }

    private void TickBroodMatriarch(KaijuEntity k, WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float speed, float scale, float dtSec, float simHour, Random rng)
    {
        float dist = MoveToward(k, k.TargetX, k.TargetZ, speed, dtSec);
        if (dist < 18f)
            PickNextUrbanTarget(k, grid, npcs, rng);

        if (k.AbilityCooldownSec <= 0f)
        {
            k.AbilityCooldownSec = k.Spec.AbilityCooldownSec;
            k.RoarFlashTimerSec = 1.6f;
            grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.ToxicPlume, k.X, k.Z, 26f, 0.9f));

            int aliveMinions = Minions.Count(m => m.IsAlive);
            int spawnCnt = Math.Min(3, MaxActiveMinions - aliveMinions);
            for (int m = 0; m < spawnCnt; m++)
            {
                float ang = (float)(rng.NextDouble() * Math.PI * 2.0);
                Minions.Add(new KaijuMinionEntity
                {
                    Id = _nextMinionId++,
                    ParentKaijuId = k.Id,
                    X = k.X + MathF.Cos(ang) * 10f,
                    Z = k.Z + MathF.Sin(ang) * 10f,
                    HeadingX = MathF.Cos(ang),
                    HeadingZ = MathF.Sin(ang),
                    ScaleHeightMeters = 2.5f
                });
            }
            k.ActiveWarningText = spawnCnt > 0 ? $"母巢孵化+{spawnCnt}子体" : "母巢毒雾喷涌";
            PendingEvents.Add(new KaijuTelemetryEvent(
                KaijuEventKind.Ability, k.Id, k.Spec.DisplayName,
                spawnCnt > 0 ? $"喷涌毒雾并孵化{spawnCnt}只2.5m子体" : "喷涌局部毒雾", k.X, k.Z, IsCritical: false));
        }
    }

    private void TickMinions(WorldGridState grid, IReadOnlyList<NPCAgent> npcs, float scale, float dtSec, float simHour)
    {
        for (int i = Minions.Count - 1; i >= 0; i--)
        {
            var m = Minions[i];
            m.LifetimeSec -= dtSec;
            if (!m.IsAlive || m.LifetimeSec <= 0f)
            {
                Minions.RemoveAt(i);
                continue;
            }
            m.AttackCooldownSec = MathF.Max(0f, m.AttackCooldownSec - dtSec);

            NPCAgent? prey = null;
            float bestD2 = 160f * 160f;
            for (int j = 0; j < npcs.Count; j++)
            {
                var n = npcs[j];
                if (!n.IsAlive || n.HasEscapedRegion || n.ShelteredInId.HasValue || n.IsBoardedEvacAircraft) continue;
                float dx = n.X - m.X;
                float dz = n.Z - m.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestD2) { bestD2 = d2; prey = n; }
            }

            if (prey != null)
            {
                float dx = prey.X - m.X;
                float dz = prey.Z - m.Z;
                float dist = MathF.Sqrt(dx * dx + dz * dz);
                if (dist > 0.5f)
                {
                    m.HeadingX = dx / dist;
                    m.HeadingZ = dz / dist;
                    float spd = 5.4f * Math.Clamp(HazardIntensityScale, 0.55f, 1.0f);
                    m.X += m.HeadingX * MathF.Min(dist, spd * dtSec);
                    m.Z += m.HeadingZ * MathF.Min(dist, spd * dtSec);
                }
                if (dist <= 3.2f && m.AttackCooldownSec <= 0f)
                {
                    m.AttackCooldownSec = 2.2f;
                    ApplyKaijuDamage(prey, 0.14f * scale, simHour, "母巢子体扑咬");
                }
            }
        }
    }

    private void DamageNearbyVehiclesAndPeople(KaijuEntity k, float radius, float dmg, IReadOnlyList<VehicleAgent> vehicles, IReadOnlyList<NPCAgent> npcs, float simHour, string cause)
    {
        float r2 = radius * radius;
        for (int i = 0; i < vehicles.Count; i++)
        {
            var v = vehicles[i];
            if (v.IsDestroyed) continue;
            float dx = v.X - k.X;
            float dz = v.Z - k.Z;
            if (dx * dx + dz * dz <= r2)
                DestroyVehicleAndEjectPassengers(v, npcs, simHour, cause);
        }
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive || n.HasEscapedRegion || n.ShelteredInId.HasValue) continue;
            float dx = n.X - k.X;
            float dz = n.Z - k.Z;
            if (dx * dx + dz * dz <= r2)
                ApplyKaijuDamage(n, dmg, simHour, cause);
        }
    }

    private void DamageNearbyShelters(float x, float z, float radius, float integrityDrop)
    {
        if (_shelters == null) return;
        float r2 = radius * radius;
        for (int i = 0; i < _shelters.Count; i++)
        {
            var sh = _shelters[i];
            if (!sh.IsOperational) continue;
            float dx = sh.X - x;
            float dz = sh.Z - z;
            if (dx * dx + dz * dz <= r2)
                sh.Integrity = MathF.Max(0f, sh.Integrity - integrityDrop);
        }
    }

    private static void DestroyVehicleAndEjectPassengers(VehicleAgent v, IReadOnlyList<NPCAgent> npcs, float simHour, string cause)
    {
        v.IsDestroyed = true;
        v.IsAbandoned = true;
        v.Fuel = 0f;
        v.CurrentSpeedMps = 0f;
        for (int p = 0; p < v.PassengerIds.Count; p++)
        {
            int pid = v.PassengerIds[p];
            if (pid < 0 || pid >= npcs.Count) continue;
            var npc = npcs[pid];
            npc.VehicleId = null;
            if (npc.IsAlive)
                ApplyKaijuDamage(npc, 0.48f, simHour, cause);
        }
        v.PassengerIds.Clear();
    }

    private static void ApplyKaijuDamage(NPCAgent n, float amount, float simHour, string cause)
    {
        if (!n.IsAlive) return;
        float shield = n.ActiveBlastShield * 0.45f;
        float realDmg = MathF.Max(0.02f, amount * (1f - shield));
        if (n.EquippedTool != null && n.ActiveBlastShield > 0.1f)
        {
            n.EquippedTool.Durability = MathF.Max(0f, n.EquippedTool.Durability - 0.16f);
            n.ToolSavesCount++;
        }
        n.Health -= n.ScaleIncomingDamage(realDmg);
        if (n.Health <= 0f)
        {
            n.Health = 0f;
            n.CurrentAction = ActionType.Dead;
            n.CauseOfDeath = DeathCause.DynamicAnomaly;
            n.CustomDeathCauseLabel = cause;
            n.PushMemory(simHour, $"遭遇{cause}不幸遇难", 1.0f);
        }
        else
        {
            n.Panic = MathF.Min(1.0f, n.Panic + 0.35f);
        }
    }

    private static float MoveToward(KaijuEntity k, float tx, float tz, float speed, float dtSec)
    {
        float dx = tx - k.X;
        float dz = tz - k.Z;
        float dist = MathF.Sqrt(dx * dx + dz * dz);
        if (dist > 0.2f)
        {
            k.HeadingX = dx / dist;
            k.HeadingZ = dz / dist;
            float step = MathF.Min(dist, speed * dtSec);
            k.X += k.HeadingX * step;
            k.Z += k.HeadingZ * step;
        }
        return dist;
    }

    private void PickNextUrbanTarget(KaijuEntity k, WorldGridState grid, IReadOnlyList<NPCAgent> npcs, Random rng)
    {
        if (_layout != null && rng.NextDouble() < 0.45)
        {
            var spots = new[] { _layout.CenterSquarePoint, _layout.HospitalPoint, _layout.SupermarketPoint, _layout.LibraryPoint };
            var pick = spots[rng.Next(spots.Length)];
            k.TargetX = pick.X;
            k.TargetZ = pick.Z;
            return;
        }
        var (cx, cz) = FindDensestLivingCluster(npcs, grid.MapSize * 0.5f, 0f, _layout?.UrbanCenterZ ?? 20f);
        k.TargetX = cx;
        k.TargetZ = cz;
    }

    private static (float X, float Z) FindDensestLivingCluster(IReadOnlyList<NPCAgent> npcs, float half, float fallbackX, float fallbackZ)
    {
        float sumX = 0f, sumZ = 0f;
        int cnt = 0;
        for (int i = 0; i < npcs.Count; i++)
        {
            var n = npcs[i];
            if (!n.IsAlive || n.HasEscapedRegion || n.ShelteredInId.HasValue) continue;
            sumX += n.X;
            sumZ += n.Z;
            cnt++;
        }
        if (cnt == 0) return (fallbackX, fallbackZ);
        return (Math.Clamp(sumX / cnt, -half * 0.8f, half * 0.8f), Math.Clamp(sumZ / cnt, -half * 0.8f, half * 0.8f));
    }

    private static float PointToSegmentDistSq(float px, float pz, float ax, float az, float bx, float bz)
    {
        float vx = bx - ax, vz = bz - az;
        float len2 = vx * vx + vz * vz;
        float t = len2 > 0.001f ? Math.Clamp(((px - ax) * vx + (pz - az) * vz) / len2, 0f, 1f) : 0f;
        float qx = ax + vx * t, qz = az + vz * t;
        return (px - qx) * (px - qx) + (pz - qz) * (pz - qz);
    }
}
