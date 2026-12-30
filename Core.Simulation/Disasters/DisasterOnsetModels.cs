using Core.Simulation.World;

namespace Core.Simulation.Disasters;

public enum DisasterOnsetCinematicState : byte
{
    None = 0,
    OnsetStrike = 1,    // 灾爆统一登场演出（~5.5s，3.5s 撞击帧前暂缓视野外瞬杀致死）
    MitigatedRepel = 2  // 灾前满破 100% 拦截逆转演出（~4.0s，巨浪削退/寒潮消散/拦截陨石/击退巨兽）
}

/// <summary>
/// 全灾种 7 大统一视觉演出家族（涵盖所有内置灾难、无限原创灾种与 5 大怪兽原型）
/// </summary>
public enum DisasterOnsetFamily : byte
{
    TsunamiFlood = 0,      // 海啸/洪水：东南海湾 ~225m，退潮露底 1.0s 再猛抬巨浪冲岸
    BlizzardFreeze = 1,    // 极寒/暴雪：北山->中城 ~250m，冰蓝霜环横扫 + 3s 速冻海湾与屋顶覆雪
    QuakeRift = 2,         // 地震/地裂：主街 ~215m，低频强震 + 连续 4-6 座永久焦坑/碎瓦砾/滚石
    MeteorVolcanoBomb = 3, // 火山/陨石/轰炸/核爆：全景 ~295m，3-5 条白烟弧线弹道 + HDR 火核 + 蘑菇烟
    StormEmpAlien = 4,     // 磁暴/雷暴/外星：东北铁塔->广场 ~220m，压暗影棚 + 暖光频闪骤灭 + 紫白巨雷
    PlagueToxicSpore = 5,  // 疫病/毒雾/孢子：爆发源点 ~185m，影棚转枯绿 + 源点喷出旋转毒云顺风平铺
    KaijuInvasion = 6      // 怪兽入侵：登陆点 175m-190m，5 大原型专属登场，Ⅳ 级双兽隔 18-22s 错峰二连演出
}

public sealed record DisasterOnsetPlan(
    DisasterOnsetCinematicState State,
    DisasterOnsetFamily Family,
    float FocusX,
    float FocusZ,
    float ZoomMeters,
    float PitchRad,
    float DurationSec,
    float ImpactTimeSec,
    string TitleText,
    string SubtitleText,
    int KaijuId = -1,
    KaijuArchetypeId? KaijuArchetype = null)
{
    public bool IsMitigated => State == DisasterOnsetCinematicState.MitigatedRepel;
}

public readonly record struct DisasterOnsetImpactEvent(
    DisasterOnsetPlan Plan,
    int WitnessNpcId);

/// <summary>
/// 7 大演出家族自动路由器（纯 C#，零 Godot 依赖）：覆盖内置灾难、22 原型、无限原创 ProceduralDisasterModule 与怪兽入侵
/// </summary>
public static class DisasterOnsetRouter
{
    public const float DefaultOnsetDurationSec = 5.5f;
    public const float DefaultImpactTimeSec = 3.5f;
    public const float DefaultMitigatedDurationSec = 4.0f;
    public const float DefaultStaggerSecondKaijuSec = 20.0f; // 18~22s 错峰二连演出

    public static DisasterOnsetFamily ClassifyFamily(IReadOnlyList<IDisasterModule> disasters)
    {
        if (disasters == null || disasters.Count == 0)
            return DisasterOnsetFamily.MeteorVolcanoBomb;

        // 优先检查怪兽入侵
        for (int i = 0; i < disasters.Count; i++)
            if (disasters[i] is KaijuInvasionModule)
                return DisasterOnsetFamily.KaijuInvasion;

        for (int i = 0; i < disasters.Count; i++)
        {
            var d = disasters[i];
            string nm = d.Name ?? string.Empty;

            if (nm.Contains("海啸", StringComparison.Ordinal)
                || nm.Contains("洪水", StringComparison.Ordinal)
                || nm.Contains("洪涝", StringComparison.Ordinal)
                || nm.Contains("内涝", StringComparison.Ordinal)
                || nm.Contains("倒灌", StringComparison.Ordinal)
                || nm.Contains("泥石流", StringComparison.Ordinal)
                || nm.Contains("溃坝", StringComparison.Ordinal)
                || nm.Contains("风暴潮", StringComparison.Ordinal)
                || nm.Contains("潮汐", StringComparison.Ordinal)
                || nm.Contains("涨潮", StringComparison.Ordinal)
                || nm.Contains("巨浪", StringComparison.Ordinal))
                return DisasterOnsetFamily.TsunamiFlood;

            if (nm.Contains("极寒", StringComparison.Ordinal)
                || nm.Contains("暴雪", StringComparison.Ordinal)
                || nm.Contains("暴风雪", StringComparison.Ordinal)
                || nm.Contains("冰封", StringComparison.Ordinal)
                || nm.Contains("寒潮", StringComparison.Ordinal)
                || nm.Contains("冻", StringComparison.Ordinal))
                return DisasterOnsetFamily.BlizzardFreeze;

            if (nm.Contains("地震", StringComparison.Ordinal)
                || nm.Contains("地裂", StringComparison.Ordinal)
                || nm.Contains("余震", StringComparison.Ordinal)
                || nm.Contains("裂谷", StringComparison.Ordinal)
                || nm.Contains("坍塌", StringComparison.Ordinal))
                return DisasterOnsetFamily.QuakeRift;

            if (d is AlienInvasionModule
                || nm.Contains("磁暴", StringComparison.Ordinal)
                || nm.Contains("雷暴", StringComparison.Ordinal)
                || nm.Contains("雷云", StringComparison.Ordinal)
                || nm.Contains("太阳风暴", StringComparison.Ordinal)
                || nm.Contains("EMP", StringComparison.OrdinalIgnoreCase)
                || nm.Contains("外星", StringComparison.Ordinal))
                return DisasterOnsetFamily.StormEmpAlien;

            if (d is PlagueDisasterModule || d is ZombieDisasterModule
                || nm.Contains("疫", StringComparison.Ordinal)
                || nm.Contains("瘟疫", StringComparison.Ordinal)
                || nm.Contains("病毒", StringComparison.Ordinal)
                || nm.Contains("毒", StringComparison.Ordinal)
                || nm.Contains("孢子", StringComparison.Ordinal)
                || nm.Contains("酸雨", StringComparison.Ordinal)
                || nm.Contains("纳米", StringComparison.Ordinal)
                || nm.Contains("丧尸", StringComparison.Ordinal))
                return DisasterOnsetFamily.PlagueToxicSpore;

            if (d is WarBombingModule || d is FireDisasterModule
                || nm.Contains("火山", StringComparison.Ordinal)
                || nm.Contains("陨石", StringComparison.Ordinal)
                || nm.Contains("轰炸", StringComparison.Ordinal)
                || nm.Contains("核", StringComparison.Ordinal)
                || nm.Contains("战争", StringComparison.Ordinal)
                || nm.Contains("火", StringComparison.Ordinal)
                || nm.Contains("热浪", StringComparison.Ordinal)
                || nm.Contains("熔岩", StringComparison.Ordinal))
                return DisasterOnsetFamily.MeteorVolcanoBomb;

            // 无限原创 ProceduralDisasterModule：按 7 维物理伤害峰值自动归类
            if (d is ProceduralDisasterModule pm)
            {
                var p = pm.Profile;
                if (p.ThermalExtreme >= 0.65f && p.FireHeat < 0.35f) return DisasterOnsetFamily.BlizzardFreeze;
                if (p.EmpDisrupt >= 0.68f && p.EmpDisrupt >= p.FireHeat && p.EmpDisrupt >= p.ToxicBio) return DisasterOnsetFamily.StormEmpAlien;
                if (p.ToxicBio >= 0.58f || p.BioMutation >= 0.58f) return DisasterOnsetFamily.PlagueToxicSpore;
                if (p.KineticShock >= 0.72f && p.FireHeat < 0.45f) return DisasterOnsetFamily.QuakeRift;
                return DisasterOnsetFamily.MeteorVolcanoBomb;
            }
        }

        return DisasterOnsetFamily.MeteorVolcanoBomb;
    }

    public static DisasterOnsetPlan BuildPlan(
        DisasterOnsetCinematicState state,
        IReadOnlyList<IDisasterModule> disasters,
        CityLayout layout,
        KaijuEntity? kaiju = null)
    {
        var family = kaiju != null ? DisasterOnsetFamily.KaijuInvasion : ClassifyFamily(disasters);
        bool mitigated = state == DisasterOnsetCinematicState.MitigatedRepel;
        float half = layout.HalfSize;
        string disTitle = disasters.Count > 0 ? disasters[0].Name : "未知灾变";

        (float fx, float fz, float zoom, float pitch, string title, string sub) = family switch
        {
            DisasterOnsetFamily.TsunamiFlood => (
                half * 0.55f, half * 0.55f, 225f, 0.54f,
                mitigated ? "蓝盾消浪 · 海啸被成功削退" : "巨浪逼近 · 海啸倒灌警报",
                mitigated ? "沿海围堰与导流阵列生效，狂涛稳步回落" : $"{disTitle} · 东南海湾先退潮后狂涌"),

            DisasterOnsetFamily.BlizzardFreeze => (
                0f, -half * 0.12f, 250f, 0.56f,
                mitigated ? "热网贯通 · 极寒锋面消散" : "极寒压境 · 全城速冻警报",
                mitigated ? "城内供暖与应急热源启动，冰霜开始退却" : $"{disTitle} · 北山霜环横扫中城与海湾"),

            DisasterOnsetFamily.QuakeRift => (
                layout.CenterSquarePoint.X, layout.CenterSquarePoint.Z, 215f, 0.58f,
                mitigated ? "减震锚定 · 地脉震荡平息" : "地裂爆发 · 主街强震警报",
                mitigated ? "主干道阻尼与支护生效，断层余震大幅衰减" : $"{disTitle} · 沿街连续炸裂与北山滚石"),

            DisasterOnsetFamily.MeteorVolcanoBomb => (
                0f, layout.UrbanCenterZ * 0.4f, 295f, 0.62f,
                mitigated ? "高空拦截 · 火雨被成功化解" : "天火坠落 · 毁灭打击警报",
                mitigated ? "防空拦截弹道与隔离带生效，威胁提前解除" : $"{disTitle} · 白烟弧线弹道覆盖城区"),

            DisasterOnsetFamily.StormEmpAlien => (
                layout.HelipadPoint.X * 0.55f, layout.HelipadPoint.Z * 0.45f, 220f, 0.55f,
                mitigated ? "铁塔导雷 · 磁暴脉冲消解" : "强磁雷暴 · 全城断电警报",
                mitigated ? "避雷与屏蔽网络并网，电离干扰被导出" : $"{disTitle} · 东北铁塔遭紫白巨雷轰击"),

            DisasterOnsetFamily.PlagueToxicSpore => (
                layout.HospitalPoint.X * 0.65f, layout.HospitalPoint.Z * 0.65f, 185f, 0.56f,
                mitigated ? "抑菌中和 · 毒云彻底消散" : "生化泄露 · 毒雾扩散警报",
                mitigated ? "复合抑菌雾化喷洒成功，病原浓度清零" : $"{disTitle} · 源点孢子毒云顺风平铺"),

            DisasterOnsetFamily.KaijuInvasion => BuildKaijuTuple(kaiju, layout, mitigated, disTitle),
            _ => (0f, 0f, 260f, 0.58f, disTitle, "危机状态更新")
        };

        float dur = mitigated ? DefaultMitigatedDurationSec : DefaultOnsetDurationSec;
        float impact = mitigated ? dur * 0.55f : DefaultImpactTimeSec;
        return new DisasterOnsetPlan(
            state, family, fx, fz, zoom, pitch, dur, impact, title, sub,
            kaiju?.Id ?? -1, kaiju?.ArchetypeId);
    }

    private static (float, float, float, float, string, string) BuildKaijuTuple(
        KaijuEntity? k, CityLayout layout, bool mitigated, string disTitle)
    {
        float half = layout.HalfSize;
        if (k == null)
        {
            return (half * 0.45f, half * 0.45f, 182f, 0.52f,
                mitigated ? "次声共振 · 巨兽被迫撤退" : "巨兽降临 · 灭城警报",
                mitigated ? "全功率驱离阵列启动，目标巨兽退回外海" : disTitle);
        }

        float zoom = k.ArchetypeId == KaijuArchetypeId.SkySovereign ? 188f : 178f;
        string kName = k.Spec.DisplayName;
        if (mitigated)
        {
            return (k.X, k.Z, zoom, 0.52f,
                $"声波击退 · {k.Spec.ShortTag}撤离",
                $"多点次声波/电磁阵列共振成功，{kName}被逼退回外域");
        }

        return k.ArchetypeId switch
        {
            KaijuArchetypeId.BreathTitan => (half * 0.58f, half * 0.58f, 180f, 0.50f,
                $"巨兽登岸 · {kName}", "东南树脂海湾破水登岸，核能背鳍亮起"),
            KaijuArchetypeId.ApexBrawler => (-half * 0.58f, -half * 0.50f, 178f, 0.50f,
                $"崖顶跃落 · {kName}", "西北岩山巨猿腾空砸落震碎街区"),
            KaijuArchetypeId.SkySovereign => (layout.HelipadPoint.X * 0.85f, layout.HelipadPoint.Z * 0.85f, 188f, 0.48f,
                $"翼影俯冲 · {kName}", "双白烟俯冲直扑东北停机坪实施制空封锁"),
            KaijuArchetypeId.SubterraneanWorm => (layout.CenterSquarePoint.X, layout.CenterSquarePoint.Z + 38f, 176f, 0.54f,
                $"破土袭城 · {kName}", "地面震裂掀翻土石，巨兽自地底钻出"),
            _ => (-half * 0.48f, layout.UrbanCenterZ, 178f, 0.52f,
                $"毒雾降临 · {kName}", "母巢兽喷涌毒雾并弧线散射高速子体")
        };
    }
}

/// <summary>
/// 全灾种统一登场与满破拦截演出状态机（纯 C#，零改动 Engine.TimeScale）
/// </summary>
public sealed class DisasterOnsetDirector
{
    public DisasterOnsetCinematicState State { get; private set; } = DisasterOnsetCinematicState.None;
    public DisasterOnsetPlan? ActivePlan { get; private set; }
    public float ElapsedSec { get; private set; }
    public bool ImpactTriggered { get; private set; }
    public bool HasPlayedInitialOnset { get; private set; }
    public bool HasPendingSecondKaiju { get; private set; }
    public float SecondKaijuCountdownSec { get; private set; }
    public bool SecondKaijuTriggered { get; private set; }

    public DisasterOnsetPlan? PendingPresentationStartPlan { get; private set; }
    public bool PendingImpactCallback { get; private set; }
    public DisasterOnsetPlan? LastImpactPlan { get; private set; }

    public float RemainingSec => ActivePlan == null ? 0f : MathF.Max(0f, ActivePlan.DurationSec - ElapsedSec);
    public float NormalizedProgress01 => ActivePlan == null || ActivePlan.DurationSec <= 0.01f
        ? 0f
        : Math.Clamp(ElapsedSec / ActivePlan.DurationSec, 0f, 1f);

    /// <summary>
    /// 在 OnsetStrike 期间且 3.5s 撞击帧落地前暂缓首批视野外瞬杀致死结算
    /// </summary>
    public bool ShouldHoldLethalDamage =>
        State == DisasterOnsetCinematicState.OnsetStrike && !ImpactTriggered;

    public void Reset()
    {
        State = DisasterOnsetCinematicState.None;
        ActivePlan = null;
        ElapsedSec = 0f;
        ImpactTriggered = false;
        HasPlayedInitialOnset = false;
        HasPendingSecondKaiju = false;
        SecondKaijuCountdownSec = 0f;
        SecondKaijuTriggered = false;
        PendingPresentationStartPlan = null;
        PendingImpactCallback = false;
        LastImpactPlan = null;
    }

    public DisasterOnsetPlan BeginOnsetStrike(
        IReadOnlyList<IDisasterModule> disasters,
        CityLayout layout,
        KaijuEntity? kaiju = null,
        bool isStaggeredSecond = false)
    {
        var plan = DisasterOnsetRouter.BuildPlan(DisasterOnsetCinematicState.OnsetStrike, disasters, layout, kaiju);
        State = DisasterOnsetCinematicState.OnsetStrike;
        ActivePlan = plan;
        ElapsedSec = 0f;
        ImpactTriggered = false;
        PendingPresentationStartPlan = plan;
        PendingImpactCallback = false;
        if (!isStaggeredSecond)
            HasPlayedInitialOnset = true;
        return plan;
    }

    public DisasterOnsetPlan BeginMitigatedRepel(
        IReadOnlyList<IDisasterModule> disasters,
        CityLayout layout,
        KaijuEntity? kaiju = null)
    {
        var plan = DisasterOnsetRouter.BuildPlan(DisasterOnsetCinematicState.MitigatedRepel, disasters, layout, kaiju);
        State = DisasterOnsetCinematicState.MitigatedRepel;
        ActivePlan = plan;
        ElapsedSec = 0f;
        ImpactTriggered = false;
        HasPendingSecondKaiju = false;
        PendingPresentationStartPlan = plan;
        PendingImpactCallback = false;
        return plan;
    }

    public void ScheduleSecondKaijuStaggeredOnset(float delaySec = DisasterOnsetRouter.DefaultStaggerSecondKaijuSec)
    {
        if (SecondKaijuTriggered) return;
        HasPendingSecondKaiju = true;
        SecondKaijuCountdownSec = Math.Clamp(delaySec, 18f, 22f);
    }

    public DisasterOnsetPlan? ConsumePresentationStartPlan()
    {
        var p = PendingPresentationStartPlan;
        PendingPresentationStartPlan = null;
        return p;
    }

    public DisasterOnsetPlan? ConsumeImpactFrameEvent()
    {
        if (!PendingImpactCallback) return null;
        PendingImpactCallback = false;
        return LastImpactPlan;
    }

    /// <summary>
    /// 推进演出时间轴（返回 true 表示本帧刚好触发了第二只怪兽的错峰登场请求）
    /// </summary>
    public bool Tick(float dtSec)
    {
        float safeDt = Math.Clamp(dtSec, 0f, 0.25f);
        bool releaseSecondKaiju = false;

        if (ActivePlan != null)
        {
            ElapsedSec += safeDt;
            if (!ImpactTriggered && ElapsedSec >= ActivePlan.ImpactTimeSec)
            {
                ImpactTriggered = true;
                PendingImpactCallback = true;
                LastImpactPlan = ActivePlan;
            }
            if (ElapsedSec >= ActivePlan.DurationSec)
            {
                State = DisasterOnsetCinematicState.None;
                ActivePlan = null;
                ElapsedSec = 0f;
            }
        }

        if (HasPendingSecondKaiju && State == DisasterOnsetCinematicState.None)
        {
            SecondKaijuCountdownSec -= safeDt;
            if (SecondKaijuCountdownSec <= 0f)
            {
                HasPendingSecondKaiju = false;
                SecondKaijuTriggered = true;
                releaseSecondKaiju = true;
            }
        }
        else if (HasPendingSecondKaiju)
        {
            SecondKaijuCountdownSec = MathF.Max(0.5f, SecondKaijuCountdownSec - safeDt);
        }

        return releaseSecondKaiju;
    }
}
