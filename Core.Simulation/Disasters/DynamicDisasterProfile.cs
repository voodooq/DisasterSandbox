namespace Core.Simulation.Disasters;

/// <summary>
/// 动态随机灾难的 7 种空间覆盖范围与动态移动几何形态
/// </summary>
public enum DisasterCoveragePattern : byte
{
    LocalizedCluster = 0,   // 多核局部爆发（2~4 处随机核心区，缓慢渗透）
    SweepingFront = 1,      // 单向推进锋面（360° 随机来向，含由北向南倒灌横扫）
    MovingEye = 2,          // 游走风暴眼（1~2 个高危移动涡旋/云团绕城游走）
    PincerEncirclement = 3, // 四面缩圈合围（从地图四周向随机安全岛不断压缩）
    ScatteredStrikes = 4,   // 全域/划区随机天降打击（陨石/雷暴/余震随机落点）
    CitywideBlanket = 5,    // 全城弥漫波峰笼罩（大面积覆盖，强度呈波浪阵发）
    SafeZoneAmbush = 6      // 高地/广场逆向异变（优先在北山避难高地或中心广场爆发）
}

/// <summary>
/// 开放式动态灾难蓝图：可由本地大模型自由原创，也可由程序化随机工厂组合生成；
/// 通过 7 维通用物理权重与 7 种空间覆盖形态无缝映射至物理仿真引擎与 3D 视觉渲染。
/// </summary>
public sealed class DynamicDisasterProfile
{
    public string Name { get; init; } = "未知异变灾害";
    public string Description { get; init; } = string.Empty;
    public string DeathCauseLabel { get; init; } = "异常灾害遇难";
    public string PrecursorHint { get; init; } = "气象与环境监测站捕获到前所未见的剧烈异常波动";

    public DisasterCoveragePattern CoveragePattern { get; init; } = DisasterCoveragePattern.LocalizedCluster;
    /// <summary>
    /// 目标空间覆盖强度比例 [0.30, 1.00]（控制风暴眼半径、推进宽度、受灾区域占比）
    /// </summary>
    public float CoverageRatio { get; init; } = 0.55f;

    // 7 维通用物理灾害权重（均在 [0, 1] 之间）
    public float FireHeat { get; init; }       // 烈焰/熔岩/高温灼烧 -> 写入 FireIntensity & SmokeDensity（灭火工具克制）
    public float ToxicBio { get; init; }       // 毒雾/酸雨/辐射/毒气 -> 写入 AnomalyHazard/Pathogen（医疗防毒工具克制）
    public float KineticShock { get; init; }   // 地震/陨石/龙卷风/气浪 -> 定期爆发冲击波、毁路毁车（防爆护盾与掩体克制）
    public float ThermalExtreme { get; init; } // 极寒暴风雪/极端热浪 -> 持续环境失温/中暑与加速耗粮（掩体与工具克制）
    public float EmpDisrupt { get; init; }     // 地磁 EMP/强泥石流 -> 覆盖区内车辆电子失灵抛锚与路网阻断（机动抢修工具克制）
    public float SupplySpoilage { get; init; } // 粮食加速腐败/污染/消耗
    public float BioMutation { get; init; }    // 孢子/异变诱发感染传播

    // 3D 异变雾场 RGB 视觉主题色 [0, 1]
    public float ColorR { get; init; } = 0.42f;
    public float ColorG { get; init; } = 0.85f;
    public float ColorB { get; init; } = 0.96f;

    /// <summary>
    /// 瞬时打击视觉风格：explosion / beam / shock / plume
    /// </summary>
    public string StrikeVfxStyle { get; init; } = "shock";

    public bool GeneratedByLlm { get; init; }

    public string GetCoveragePatternLabel() => CoveragePattern switch
    {
        DisasterCoveragePattern.LocalizedCluster   => "多核局部爆发",
        DisasterCoveragePattern.SweepingFront      => "推进灾害锋面",
        DisasterCoveragePattern.MovingEye          => "游走风暴眼",
        DisasterCoveragePattern.PincerEncirclement => "四面缩圈合围",
        DisasterCoveragePattern.ScatteredStrikes   => "随机天降打击",
        DisasterCoveragePattern.CitywideBlanket    => "全城波峰笼罩",
        DisasterCoveragePattern.SafeZoneAmbush     => "高地逆向异变",
        _                                          => "随机蔓延"
    };

    public string GetCoverageSummary() =>
        $"{GetCoveragePatternLabel()}·约{MathF.Round(Math.Clamp(CoverageRatio, 0.25f, 1.0f) * 100f):F0}%";

    public string BuildShortMechanicSummary()
    {
        var tags = new List<string>(4);
        if (FireHeat >= 0.35f) tags.Add("炽焰高温");
        if (ToxicBio >= 0.35f) tags.Add("毒雾/酸蚀");
        if (KineticShock >= 0.35f) tags.Add("剧烈冲击毁路");
        if (ThermalExtreme >= 0.35f) tags.Add("极端冷热失温");
        if (EmpDisrupt >= 0.35f) tags.Add("瘫痪载具交通");
        if (SupplySpoilage >= 0.35f) tags.Add("加速耗粮腐败");
        if (BioMutation >= 0.35f) tags.Add("生物感染异变");
        string mech = tags.Count > 0 ? string.Join("/", tags.Take(3)) : "综合环境异变";
        string descPart = !string.IsNullOrWhiteSpace(Description) ? Description : mech;
        return $"{Name}({GetCoverageSummary()}): {descPart}";
    }
}
