namespace Core.Simulation.Disasters;

/// <summary>
/// 无限随机灾难程序化工厂：
/// - 内置 14 种风格迥异的新型灾变原型（极寒暴风雪、强酸雨、强烈地震、火山熔岩灰、超级龙卷风、近地陨石雨、
///   太阳风暴/EMP、剧毒氯气泄漏、极端热浪、失控纳米云、深红孢子潮、地下毒气裂谷、泥石流滑坡、高能磁暴雷云）
///   与 5 种经典灾难同台随机抽取；
/// - 每次生成均随机搭配 7 种空间覆盖形态 + 30%~100% 随机覆盖比例 + 35% 概率双灾难复合叠加！
/// </summary>
public static class RandomDisasterFactory
{
    private readonly record struct PrototypeSpec(
        string Name,
        string Description,
        string DeathCauseLabel,
        string PrecursorHint,
        float FireHeat,
        float ToxicBio,
        float KineticShock,
        float ThermalExtreme,
        float EmpDisrupt,
        float SupplySpoilage,
        float BioMutation,
        float ColorR,
        float ColorG,
        float ColorB,
        string StrikeVfxStyle);

    private static readonly PrototypeSpec[] Prototypes =
    {
        new("极寒白化暴风雪", "气温骤降至-55°C伴白毛风，露天快速失温冻伤并加速耗粮，需躲入掩体或制作保暖热源", "极寒暴风雪冻毙",
            "气象台录得极地涡旋异常南下，气压断崖暴跌", 0.0f, 0.15f, 0.25f, 0.95f, 0.45f, 0.55f, 0.0f, 0.62f, 0.88f, 1.00f, "plume"),
        new("超强酸雨毒雾", "工业云团降下强腐蚀性酸雨并弥漫黄绿酸雾，灼伤皮肤、腐蚀道路并污染未封装口粮", "强酸雨毒雾腐蚀",
            "高空云层呈现诡异硫黄色，雨水pH值骤降至2.1", 0.0f, 0.92f, 0.15f, 0.25f, 0.20f, 0.65f, 0.15f, 0.88f, 0.92f, 0.22f, "plume"),
        new("7.8级强烈地震与余震", "剧烈断层错动伴随高频毁灭余震，大面积撕裂主干道、震毁车辆并引发建筑碎落", "强震与余震坍塌",
            "多处井水浑浊冒泡，地壳监测仪录得密集微震群", 0.25f, 0.10f, 0.96f, 0.0f, 0.65f, 0.25f, 0.0f, 0.65f, 0.58f, 0.48f, "shock"),
        new("火山熔岩与灼热毒灰", "炽热熔岩波阵伴随窒息性火山灰沉降，引燃沿途街区、遮蔽视线并释放硫化物毒气", "火山熔岩毒灰吞噬",
            "地底传来低沉轰鸣，天际飘落温热灰白色粉尘", 0.90f, 0.65f, 0.55f, 0.45f, 0.35f, 0.40f, 0.0f, 0.96f, 0.36f, 0.14f, "explosion"),
        new("F5级超级龙卷风群", "高速移动的毁灭涡旋席卷城郊，瞬间卷翻车辆、扯碎道路并将露天人员抛飞重创", "超级龙卷风撕裂",
            "积雨云底部形成漏斗状暗绿旋涡，风速突破14级", 0.0f, 0.10f, 0.95f, 0.20f, 0.72f, 0.20f, 0.0f, 0.52f, 0.68f, 0.74f, "shock"),
        new("近地陨石雨撞击", "密集天外陨石碎片撕裂大气层随机轰击地表，爆出高温冲击波与连片次生大火", "近地陨石撞击",
            "天文台紧急通报近地小行星群解体，夜空划满火流星", 0.65f, 0.15f, 0.98f, 0.20f, 0.35f, 0.20f, 0.0f, 1.00f, 0.55f, 0.18f, "meteor"),
        new("高能太阳风暴与地磁EMP", "超强日冕物质抛射瘫痪覆盖区所有电子载具，强电离辐射伴随高能电弧灼伤露天人群", "太阳风暴辐射与电弧",
            "全城白昼惊现紫红极光，车载导航与电网大面积跳闸", 0.25f, 0.45f, 0.50f, 0.60f, 0.96f, 0.35f, 0.0f, 0.78f, 0.34f, 0.96f, "lightning"),
        new("化工厂剧毒氯气泄漏", "重密度翠黄氯气毒云贴地蔓延，吸入即引发剧烈肺水肿，唯有防毒滤芯或撤离毒区可活", "剧毒氯气窒息",
            "工业区方向传来刺鼻漂白粉异味，植物叶片瞬间枯黄", 0.10f, 0.96f, 0.15f, 0.0f, 0.15f, 0.50f, 0.20f, 0.76f, 0.96f, 0.26f, "plume"),
        new("56°C极端干热浪", "副热带高压锁死城市形成致命热穹顶，高温中暑、野火自燃与食物水分急速蒸干腐败", "极端热浪热射病",
            "柏油路面软化冒烟，多处变压器因高温接连过载", 0.55f, 0.10f, 0.0f, 0.95f, 0.25f, 0.88f, 0.0f, 1.00f, 0.64f, 0.24f, "plume"),
        new("失控纳米机械集群", "灰蓝色自复制微机械云团吞噬金属车辆与电子设备，对血肉造成微切割伤并扩散侵蚀", "失控纳米群侵蚀",
            "实验室报失实验微纳样本，周边金属护栏凭空雾化", 0.15f, 0.65f, 0.55f, 0.0f, 0.90f, 0.60f, 0.45f, 0.42f, 0.72f, 0.96f, "beam"),
        new("深红异变孢子红潮", "随风飘散的猩红未知菌丝孢子不仅毒性剧烈，还会寄生宿主引发二次传染蔓延", "深红孢子寄生感染",
            "排水口与草坪一夜长满发光红苔，空气弥漫甜腥味", 0.0f, 0.85f, 0.10f, 0.10f, 0.10f, 0.70f, 0.92f, 0.94f, 0.22f, 0.38f, "plume"),
        new("地下裂谷毒气喷发", "地壳裂隙喷涌高浓度硫化氢与甲烷，遇火星即连环爆燃，沿低洼道路迅速扩散", "地下毒气喷发爆燃",
            "多条街道井盖被地下高压顶飞，弥漫浓烈臭鸡蛋味", 0.68f, 0.84f, 0.62f, 0.0f, 0.35f, 0.35f, 0.0f, 0.85f, 0.76f, 0.28f, "explosion"),
        new("特大暴雨泥石流滑坡", "连续暴雨引发山洪与泥石流冲毁北部与郊区路网，冲翻车辆并淹没低洼街区", "特大泥石流掩埋",
            "山体坡面出现宽大裂缝，混浊泥浆沿排水沟倒灌", 0.0f, 0.20f, 0.85f, 0.45f, 0.88f, 0.55f, 0.15f, 0.48f, 0.42f, 0.34f, "shock"),
        new("高能超级磁暴雷云", "低空电离雷云释放密集球状闪电与电磁脉冲，持续轰击街区并瞬间瘫痪周遭车辆", "超级磁暴雷击",
            "云层内电闪持续不绝，空气充满强烈静电嗡鸣", 0.45f, 0.15f, 0.88f, 0.15f, 0.92f, 0.15f, 0.0f, 0.44f, 0.62f, 1.00f, "lightning"),
        new("超级海啸巨浪倒灌", "海底强震掀起数十米黑色巨浪自沿海倒灌全城，瞬间冲毁主干道、淹没车辆与低洼街区", "超级海啸巨浪吞噬",
            "海岸线骤然异常退潮两公里，低频海啸警报响彻全城", 0.0f, 0.25f, 0.96f, 0.40f, 0.85f, 0.72f, 0.0f, 0.16f, 0.56f, 0.86f, "shock"),
        new("特大溃坝洪水内涝", "上游水库溃坝叠加连日特大暴雨，浑浊洪水迅速淹没城区，浸泡毁坏粮仓并阻断全部陆路", "特大洪水溺亡",
            "河道水位突破百年警戒线，低洼涵洞开始猛烈倒灌", 0.0f, 0.35f, 0.86f, 0.35f, 0.82f, 0.78f, 0.25f, 0.24f, 0.54f, 0.68f, "shock"),
        new("特大干旱与全城大饥荒", "连续极旱致水源干涸、全城供应链彻底断绝，粮水消耗剧增并引发恐慌性缺粮危机", "极旱缺粮饥荒",
            "水库见底、超市货架一夜搬空，城外运粮干道全面中断", 0.25f, 0.10f, 0.0f, 0.88f, 0.20f, 0.98f, 0.0f, 0.92f, 0.72f, 0.32f, "plume"),
        new("高致死变异病毒瘟疫", "未知高传染性呼吸道病毒在城区迅速蔓延，引发剧烈高热与器官衰竭，需研制阻断药剂或严密隔离", "变异病毒瘟疫致命",
            "各大医院发热门诊一夜爆满，普通抗病毒药物全面失效", 0.0f, 0.88f, 0.0f, 0.20f, 0.10f, 0.45f, 0.96f, 0.56f, 0.88f, 0.34f, "plume"),
        new("核弹袭击与核辐射尘埃", "高空核爆释放致盲热闪光、毁灭冲击波与剧毒放射性沉降尘，覆盖区建筑焚毁且伴随核冬天降温", "核爆与强辐射致命",
            "防空雷达侦测到高超音速弹道目标迫近，全城拉响核空袭警报", 0.95f, 0.96f, 0.98f, 0.65f, 0.95f, 0.80f, 0.20f, 0.98f, 0.76f, 0.22f, "explosion"),
        new("丧尸病毒爆发围城", "神经异变病毒令感染者丧失理智疯狂扑咬活人，尸潮沿主干道迅速扩散，唯有武装防卫或逃离可活", "丧尸围城撕咬",
            "急诊室多名重伤者突然狂躁咬人，街区治安迅速失控", 0.0f, 0.55f, 0.65f, 0.0f, 0.30f, 0.55f, 0.98f, 0.48f, 0.72f, 0.28f, "shock"),
        new("外星舰队轨道入侵", "未知巨型母舰悬停平流层发射高能电离光束随机焚毁街区，并释放强电磁场瘫痪人类载具", "外星轨道光束焚毁",
            "近地轨道出现庞大金属阴影，全球无线电被规律脉冲覆盖", 0.72f, 0.35f, 0.92f, 0.25f, 0.94f, 0.35f, 0.15f, 0.68f, 0.28f, 0.98f, "beam"),
        new("国家全面战争与城区轰炸", "大规模远程火炮与空袭弹药持续覆盖城区关键枢纽，道路炸毁、建筑坍塌且火势四起", "战争轰炸冲击",
            "边境冲突全面升级，防空警报长鸣，天际出现密集战机编队", 0.82f, 0.25f, 0.96f, 0.10f, 0.70f, 0.65f, 0.0f, 0.94f, 0.46f, 0.20f, "explosion")
    };

    /// <summary>
    /// 按随机种子生成 1 个（65%）或 2 个复合（35%）动态随机灾难，覆盖形态与覆盖比例(30%~100%)均衡随机变化
    /// </summary>
    public static IDisasterModule[] CreateRandomDisasterSet(int seed, bool includeClassicDisasters = true, float compoundProbability = 0.35f)
    {
        var rng = new Random(seed ^ 0x13579BDF);
        bool isCompound = rng.NextDouble() < Math.Clamp(compoundProbability, 0f, 0.85f);
        int count = isCompound ? 2 : 1;

        var modules = new List<IDisasterModule>(count);
        var usedProtoIndices = new HashSet<int>();
        var usedClassicIndices = new HashSet<int>();

        for (int i = 0; i < count; i++)
        {
            // 约 80% 概率抽取 14 种动态多形态新灾难，20% 概率混入经典 5 类灾难保持全生态多样
            bool pickClassic = includeClassicDisasters && rng.NextDouble() < 0.20;
            if (pickClassic)
            {
                int cIdx = rng.Next(5);
                if (usedClassicIndices.Add(cIdx))
                {
                    modules.Add(cIdx switch
                    {
                        0 => new FireDisasterModule(),
                        1 => new PlagueDisasterModule(),
                        2 => new ZombieDisasterModule(),
                        3 => new AlienInvasionModule(),
                        _ => new WarBombingModule()
                    });
                    continue;
                }
            }

            var profile = CreateSingleProceduralProfile(rng, usedProtoIndices);
            modules.Add(new ProceduralDisasterModule(profile, seed + i * 97 + 13));
        }

        return modules.ToArray();
    }

    /// <summary>
    /// 仅生成一个随机新灾难蓝图（供外部复用或测试）
    /// </summary>
    public static DynamicDisasterProfile CreateRandomProfile(int seed)
    {
        var rng = new Random(seed ^ 0x62A19C);
        return CreateSingleProceduralProfile(rng, new HashSet<int>());
    }

    private static DynamicDisasterProfile CreateSingleProceduralProfile(Random rng, HashSet<int> usedProtoIndices)
    {
        int pIdx = rng.Next(Prototypes.Length);
        int tries = 0;
        while (!usedProtoIndices.Add(pIdx) && tries++ < 10)
            pIdx = (pIdx + 1) % Prototypes.Length;

        var spec = Prototypes[pIdx];
        var pattern = (DisasterCoveragePattern)rng.Next(0, 7);
        // 均衡随机覆盖范围：30% ~ 100%（全城波峰偏向 72%~100%，局部/风暴眼偏向 32%~78%）
        float coverage = pattern switch
        {
            DisasterCoveragePattern.CitywideBlanket => 0.72f + (float)rng.NextDouble() * 0.28f,
            DisasterCoveragePattern.LocalizedCluster or DisasterCoveragePattern.SafeZoneAmbush => 0.30f + (float)rng.NextDouble() * 0.45f,
            _ => 0.35f + (float)rng.NextDouble() * 0.60f
        };

        float Jitter(float baseVal) => baseVal <= 0.01f
            ? 0f
            : Math.Clamp(baseVal + (float)(rng.NextDouble() * 0.20 - 0.10), 0.05f, 1.0f);

        return new DynamicDisasterProfile
        {
            Name = spec.Name,
            Description = spec.Description,
            DeathCauseLabel = spec.DeathCauseLabel,
            PrecursorHint = spec.PrecursorHint,
            CoveragePattern = pattern,
            CoverageRatio = MathF.Round(coverage, 2),
            FireHeat = Jitter(spec.FireHeat),
            ToxicBio = Jitter(spec.ToxicBio),
            KineticShock = Jitter(spec.KineticShock),
            ThermalExtreme = Jitter(spec.ThermalExtreme),
            EmpDisrupt = Jitter(spec.EmpDisrupt),
            SupplySpoilage = Jitter(spec.SupplySpoilage),
            BioMutation = Jitter(spec.BioMutation),
            ColorR = spec.ColorR,
            ColorG = spec.ColorG,
            ColorB = spec.ColorB,
            StrikeVfxStyle = spec.StrikeVfxStyle,
            GeneratedByLlm = false
        };
    }
}
