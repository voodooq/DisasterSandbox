using Core.Simulation.Config;

namespace Core.Simulation.Disasters;

/// <summary>
/// 灾害大类预设（支持通过 .bat 环境变量 DISASTER_CATEGORY 直接指定启动灾种池）
/// </summary>
public enum DisasterCategoryPreset : byte
{
    Mixed = 0,   // 混合随机灾害（默认：~35% 怪兽 + 65% 自然与其他交替）
    Natural = 1, // 自然灾害（气象/地质/水灾/极旱/野火，严禁混入怪兽/外星/战争/丧尸）
    Kaiju = 2,        // 怪兽灾害（100% 怪兽入侵：Ⅲ 级随机单兽 / Ⅳ 级互补双兽）
    Other = 3,        // 其他灾害（工业泄漏/纳米云/孢子/瘟疫/核弹/丧尸/外星/全面战争）
    BroadcastSafe = 4 // 直播安全包（屏蔽核战/核爆/丧尸/战争/瘟疫/剧毒化工，保留合规自然与奇幻怪兽）
}

/// <summary>
/// 无限随机灾难程序化工厂：
/// - 内置 22 种风格迥异的灾变原型与 5 种经典灾难同台随机抽取；
/// - 支持按 DisasterCategoryPreset 严格筛选自然灾害 / 怪兽灾害 / 其他灾害 / 混合随机灾害；
/// - 每次生成均随机搭配 7 种空间覆盖形态 + 30%~100% 随机覆盖比例 + 双灾难复合叠加！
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
        string StrikeVfxStyle,
        DisasterCategoryPreset Category);

    private static readonly PrototypeSpec[] Prototypes =
    {
        new("极寒白化暴风雪", "气温骤降至-55°C伴白毛风，露天快速失温冻伤并加速耗粮，需躲入掩体或制作保暖热源", "极寒暴风雪冻毙",
            "气象台录得极地涡旋异常南下，气压断崖暴跌", 0.0f, 0.15f, 0.25f, 0.95f, 0.45f, 0.55f, 0.0f, 0.62f, 0.88f, 1.00f, "plume", DisasterCategoryPreset.Natural),
        new("超强酸雨毒雾", "工业云团降下强腐蚀性酸雨并弥漫黄绿酸雾，灼伤皮肤、腐蚀道路并污染未封装口粮", "强酸雨毒雾腐蚀",
            "高空云层呈现诡异硫黄色，雨水pH值骤降至2.1", 0.0f, 0.92f, 0.15f, 0.25f, 0.20f, 0.65f, 0.15f, 0.88f, 0.92f, 0.22f, "plume", DisasterCategoryPreset.Natural),
        new("7.8级强烈地震与余震", "剧烈断层错动伴随高频毁灭余震，大面积撕裂主干道、震毁车辆并引发建筑碎落", "强震与余震坍塌",
            "多处井水浑浊冒泡，地壳监测仪录得密集微震群", 0.25f, 0.10f, 0.96f, 0.0f, 0.65f, 0.25f, 0.0f, 0.65f, 0.58f, 0.48f, "shock", DisasterCategoryPreset.Natural),
        new("火山熔岩与灼热毒灰", "炽热熔岩波阵伴随窒息性火山灰沉降，引燃沿途街区、遮蔽视线并释放硫化物毒气", "火山熔岩毒灰吞噬",
            "地底传来低沉轰鸣，天际飘落温热灰白色粉尘", 0.90f, 0.65f, 0.55f, 0.45f, 0.35f, 0.40f, 0.0f, 0.96f, 0.36f, 0.14f, "explosion", DisasterCategoryPreset.Natural),
        new("F5级超级龙卷风群", "高速移动的毁灭涡旋席卷城郊，瞬间卷翻车辆、扯碎道路并将露天人员抛飞重创", "超级龙卷风撕裂",
            "积雨云底部形成漏斗状暗绿旋涡，风速突破14级", 0.0f, 0.10f, 0.95f, 0.20f, 0.72f, 0.20f, 0.0f, 0.52f, 0.68f, 0.74f, "shock", DisasterCategoryPreset.Natural),
        new("近地陨石雨撞击", "密集天外陨石碎片撕裂大气层随机轰击地表，爆出高温冲击波与连片次生大火", "近地陨石撞击",
            "天文台紧急通报近地小行星群解体，夜空划满火流星", 0.65f, 0.15f, 0.98f, 0.20f, 0.35f, 0.20f, 0.0f, 1.00f, 0.55f, 0.18f, "meteor", DisasterCategoryPreset.Natural),
        new("高能太阳风暴与地磁EMP", "超强日冕物质抛射瘫痪覆盖区所有电子载具，强电离辐射伴随高能电弧灼伤露天人群", "太阳风暴辐射与电弧",
            "全城白昼惊现紫红极光，车载导航与电网大面积跳闸", 0.25f, 0.45f, 0.50f, 0.60f, 0.96f, 0.35f, 0.0f, 0.78f, 0.34f, 0.96f, "lightning", DisasterCategoryPreset.Natural),
        new("化工厂剧毒氯气泄漏", "重密度翠黄氯气毒云贴地蔓延，吸入即引发剧烈肺水肿，唯有防毒滤芯或撤离毒区可活", "剧毒氯气窒息",
            "工业区方向传来刺鼻漂白粉异味，植物叶片瞬间枯黄", 0.10f, 0.96f, 0.15f, 0.0f, 0.15f, 0.50f, 0.20f, 0.76f, 0.96f, 0.26f, "plume", DisasterCategoryPreset.Other),
        new("56°C极端干热浪", "副热带高压锁死城市形成致命热穹顶，高温中暑、野火自燃与食物水分急速蒸干腐败", "极端热浪热射病",
            "柏油路面软化冒烟，多处变压器因高温接连过载", 0.55f, 0.10f, 0.0f, 0.95f, 0.25f, 0.88f, 0.0f, 1.00f, 0.64f, 0.24f, "plume", DisasterCategoryPreset.Natural),
        new("失控纳米机械集群", "灰蓝色自复制微机械云团吞噬金属车辆与电子设备，对血肉造成微切割伤并扩散侵蚀", "失控纳米群侵蚀",
            "实验室报失实验微纳样本，周边金属护栏凭空雾化", 0.15f, 0.65f, 0.55f, 0.0f, 0.90f, 0.60f, 0.45f, 0.42f, 0.72f, 0.96f, "beam", DisasterCategoryPreset.Other),
        new("深红异变孢子红潮", "随风飘散的猩红未知菌丝孢子不仅毒性剧烈，还会寄生宿主引发二次传染蔓延", "深红孢子寄生感染",
            "排水口与草坪一夜长满发光红苔，空气弥漫甜腥味", 0.0f, 0.85f, 0.10f, 0.10f, 0.10f, 0.70f, 0.92f, 0.94f, 0.22f, 0.38f, "plume", DisasterCategoryPreset.Other),
        new("地下裂谷毒气喷发", "地壳裂隙喷涌高浓度硫化氢与甲烷，遇火星即连环爆燃，沿低洼道路迅速扩散", "地下毒气喷发爆燃",
            "多条街道井盖被地下高压顶飞，弥漫浓烈臭鸡蛋味", 0.68f, 0.84f, 0.62f, 0.0f, 0.35f, 0.35f, 0.0f, 0.85f, 0.76f, 0.28f, "explosion", DisasterCategoryPreset.Natural),
        new("特大暴雨泥石流滑坡", "连续暴雨引发山洪与泥石流冲毁北部与郊区路网，冲翻车辆并淹没低洼街区", "特大泥石流掩埋",
            "山体坡面出现宽大裂缝，混浊泥浆沿排水沟倒灌", 0.0f, 0.20f, 0.85f, 0.45f, 0.88f, 0.55f, 0.15f, 0.48f, 0.42f, 0.34f, "shock", DisasterCategoryPreset.Natural),
        new("高能超级磁暴雷云", "低空电离雷云释放密集球状闪电与电磁脉冲，持续轰击街区并瞬间瘫痪周遭车辆", "超级磁暴雷击",
            "云层内电闪持续不绝，空气充满强烈静电嗡鸣", 0.45f, 0.15f, 0.88f, 0.15f, 0.92f, 0.15f, 0.0f, 0.44f, 0.62f, 1.00f, "lightning", DisasterCategoryPreset.Natural),
        new("超级海啸巨浪倒灌", "海底强震掀起数十米黑色巨浪自沿海倒灌全城，瞬间冲毁主干道、淹没车辆与低洼街区", "超级海啸巨浪吞噬",
            "海岸线骤然异常退潮两公里，低频海啸警报响彻全城", 0.0f, 0.25f, 0.96f, 0.40f, 0.85f, 0.72f, 0.0f, 0.16f, 0.56f, 0.86f, "shock", DisasterCategoryPreset.Natural),
        new("特大溃坝洪水内涝", "上游水库溃坝叠加连日特大暴雨，浑浊洪水迅速淹没城区，浸泡毁坏粮仓并阻断全部陆路", "特大洪水溺亡",
            "河道水位突破百年警戒线，低洼涵洞开始猛烈倒灌", 0.0f, 0.35f, 0.86f, 0.35f, 0.82f, 0.78f, 0.25f, 0.24f, 0.54f, 0.68f, "shock", DisasterCategoryPreset.Natural),
        new("特大干旱与全城大饥荒", "连续极旱致水源干涸、全城供应链彻底断绝，粮水消耗剧增并引发恐慌性缺粮危机", "极旱缺粮饥荒",
            "水库见底、超市货架一夜搬空，城外运粮干道全面中断", 0.25f, 0.10f, 0.0f, 0.88f, 0.20f, 0.98f, 0.0f, 0.92f, 0.72f, 0.32f, "plume", DisasterCategoryPreset.Natural),
        new("高致死变异病毒瘟疫", "未知高传染性呼吸道病毒在城区迅速蔓延，引发剧烈高热与器官衰竭，需研制阻断药剂或严密隔离", "变异病毒瘟疫致命",
            "各大医院发热门诊一夜爆满，普通抗病毒药物全面失效", 0.0f, 0.88f, 0.0f, 0.20f, 0.10f, 0.45f, 0.96f, 0.56f, 0.88f, 0.34f, "plume", DisasterCategoryPreset.Other),
        new("核弹袭击与核辐射尘埃", "高空核爆释放致盲热闪光、毁灭冲击波与剧毒放射性沉降尘，覆盖区建筑焚毁且伴随核冬天降温", "核爆与强辐射致命",
            "防空雷达侦测到高超音速弹道目标迫近，全城拉响核空袭警报", 0.95f, 0.96f, 0.98f, 0.65f, 0.95f, 0.80f, 0.20f, 0.98f, 0.76f, 0.22f, "explosion", DisasterCategoryPreset.Other),
        new("丧尸病毒爆发围城", "神经异变病毒令感染者丧失理智疯狂扑咬活人，尸潮沿主干道迅速扩散，唯有武装防卫或逃离可活", "丧尸围城撕咬",
            "急诊室多名重伤者突然狂躁咬人，街区治安迅速失控", 0.0f, 0.55f, 0.65f, 0.0f, 0.30f, 0.55f, 0.98f, 0.48f, 0.72f, 0.28f, "shock", DisasterCategoryPreset.Other),
        new("外星舰队轨道入侵", "未知巨型母舰悬停平流层发射高能电离光束随机焚毁街区，并释放强电磁场瘫痪人类载具", "外星轨道光束焚毁",
            "近地轨道出现庞大金属阴影，全球无线电被规律脉冲覆盖", 0.72f, 0.35f, 0.92f, 0.25f, 0.94f, 0.35f, 0.15f, 0.68f, 0.28f, 0.98f, "beam", DisasterCategoryPreset.Other),
        new("国家全面战争与城区轰炸", "大规模远程火炮与空袭弹药持续覆盖城区关键枢纽，道路炸毁、建筑坍塌且火势四起", "战争轰炸冲击",
            "边境冲突全面升级，防空警报长鸣，天际出现密集战机编队", 0.82f, 0.25f, 0.96f, 0.10f, 0.70f, 0.65f, 0.0f, 0.94f, 0.46f, 0.20f, "explosion", DisasterCategoryPreset.Other)
    };

    /// <summary>
    /// 从环境变量 DISASTER_CATEGORY 解析灾害大类（natural / kaiju / other / mixed，兼容中文别名）
    /// </summary>
    public static DisasterCategoryPreset ParseCategoryFromEnv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DisasterCategoryPreset.Mixed;
        return raw.Trim().ToLowerInvariant() switch
        {
            "natural" or "nature" or "nat" or "自然" or "自然灾害" => DisasterCategoryPreset.Natural,
            "kaiju" or "monster" or "monsters" or "beast" or "怪兽" or "怪兽灾害" or "巨兽" => DisasterCategoryPreset.Kaiju,
            "other" or "scifi" or "bio" or "war" or "manmade" or "其他" or "其他灾害" or "其它" => DisasterCategoryPreset.Other,
            "broadcast_safe" or "safe" or "live_safe" or "直播安全" or "安全包" => DisasterCategoryPreset.BroadcastSafe,
            _ => DisasterCategoryPreset.Mixed
        };
    }

    /// <summary>
    /// 从环境变量 DISASTER_INTENSITY 解析灾难烈度级别（high / abyss / standard / full，兼容中文别名）
    /// </summary>
    public static DisasterIntensityPreset ParseIntensityFromEnv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DisasterIntensityPreset.HighRiskApocalypse;
        return raw.Trim().ToLowerInvariant() switch
        {
            "abyss" or "tier4" or "4" or "灭世" or "灭世深渊" or "iv" => DisasterIntensityPreset.AbyssTier4,
            "standard" or "std" or "2-4" or "标准" or "标准演化" => DisasterIntensityPreset.StandardEvolution,
            "full" or "all" or "1-4" or "random" or "全谱" or "全谱随机" => DisasterIntensityPreset.FullRandom,
            _ => DisasterIntensityPreset.HighRiskApocalypse
        };
    }

    /// <summary>
    /// 按环境变量 DISASTER_TYPE 精确创建某一特定灾难（优先级高于 DISASTER_CATEGORY；留空返回 false）
    /// </summary>
    public static bool TryCreateBySpecificTypeKey(
        string? rawKey,
        int seed,
        DisasterIntensityPreset intensityPreset,
        out IDisasterModule[] modules)
    {
        modules = Array.Empty<IDisasterModule>();
        if (string.IsNullOrWhiteSpace(rawKey)) return false;

        string key = rawKey.Trim().ToLowerInvariant();
        IDisasterModule[]? built = key switch
        {
            "kaiju_duo" or "duo" or "双兽" or "海空夹击" =>
                new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: true, KaijuArchetypeId.BreathTitan, KaijuArchetypeId.SkySovereign) },
            "kaiju_titan" or "dino" or "巨蜥" or "核能巨蜥" =>
                new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, KaijuArchetypeId.BreathTitan) },
            "kaiju_ape" or "yeti" or "巨猿" or "泰坦巨猿" =>
                new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, KaijuArchetypeId.ApexBrawler) },
            "kaiju_dragon" or "dragon" or "翼皇" or "灾厄翼皇" =>
                new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, KaijuArchetypeId.SkySovereign) },
            "kaiju_worm" or "worm" or "squidle" or "钻地兽" or "地脉钻地兽" =>
                new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, KaijuArchetypeId.SubterraneanWorm) },
            "kaiju_brood" or "brood" or "armabee" or "母巢兽" or "深渊母巢兽" =>
                new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, KaijuArchetypeId.BroodMatriarch) },
            "fire" or "火灾" or "特大火灾" => new IDisasterModule[] { new FireDisasterModule() },
            "plague" or "瘟疫" or "致命瘟疫" => new IDisasterModule[] { new PlagueDisasterModule() },
            "zombie" or "丧尸" or "僵尸" or "僵尸潮" => new IDisasterModule[] { new ZombieDisasterModule() },
            "alien" or "外星" or "外星人" or "外星入侵" => new IDisasterModule[] { new AlienInvasionModule() },
            "war" or "战争" or "轰炸" => new IDisasterModule[] { new WarBombingModule() },
            "fire_plague" or "火灾+瘟疫" => new IDisasterModule[] { new FireDisasterModule(), new PlagueDisasterModule() },
            _ => null
        };

        if (built == null)
        {
            // 按中英文别名匹配 22 种动态原型
            string? protoHint = key switch
            {
                "blizzard" or "snow" => "暴风雪",
                "acid" or "acid_rain" => "酸雨",
                "quake" or "earthquake" => "地震",
                "volcano" or "lava" => "火山",
                "tornado" => "龙卷风",
                "meteor" => "陨石",
                "solar_emp" or "emp" => "太阳风暴",
                "chlorine" or "gas" => "氯气",
                "heatwave" => "干热浪",
                "nanobot" or "nano" => "纳米",
                "spore" => "孢子",
                "rift" => "裂谷",
                "mudslide" or "landslide" => "泥石流",
                "storm" or "lightning" => "磁暴雷云",
                "tsunami" => "海啸",
                "flood" => "洪水",
                "drought" or "famine" => "饥荒",
                "nuke" or "nuclear" => "核弹",
                _ => key
            };

            for (int i = 0; i < Prototypes.Length; i++)
            {
                if (Prototypes[i].Name.Contains(protoHint, StringComparison.OrdinalIgnoreCase))
                {
                    var p = BuildProfileFromSpec(Prototypes[i], new Random(seed ^ 0x7E1234));
                    var cal = CalibrateProfilesForPreset(new[] { p }, intensityPreset, seed, treatAsCompoundOverride: false);
                    built = new IDisasterModule[] { new ProceduralDisasterModule(cal[0], seed + 13) };
                    break;
                }
            }
        }

        if (built == null) return false;
        ApplyIntensityPresetToModules(built, intensityPreset, seed);
        modules = built;
        return true;
    }

    /// <summary>
    /// 判断指定灾难模块名是否属于某个灾害大类（便于单测与 UI 展示）
    /// </summary>
    public static bool IsPrototypeInCategory(string name, DisasterCategoryPreset category)
    {
        if (category == DisasterCategoryPreset.Mixed) return true;
        if (category == DisasterCategoryPreset.BroadcastSafe)
            return Live.BroadcastContentGuard.IsBroadcastSafeDisasterTitle(name);
        if (category == DisasterCategoryPreset.Kaiju)
            return name.Contains("怪兽", StringComparison.Ordinal) || name.Contains("巨兽", StringComparison.Ordinal);

        for (int i = 0; i < Prototypes.Length; i++)
        {
            if (Prototypes[i].Name == name)
                return Prototypes[i].Category == category;
        }
        return false;
    }

    /// <summary>
    /// 按指定灾害大类生成灾难组合（严禁越界混入其他大类）：
    /// - Natural：仅自然灾害池 + 经典火灾；
    /// - Kaiju：100% 怪兽入侵（Ⅲ 级单兽 / Ⅳ 级互补双兽）；
    /// - Other：仅工业/纳米/孢子/瘟疫/核战/丧尸/外星/战争池；
    /// - Mixed：默认混合随机（~35% 怪兽 + 65% 自然/其他交替）。
    /// </summary>
    public static IDisasterModule[] CreateRandomDisasterSetByCategory(
        int seed,
        DisasterIntensityPreset intensityPreset,
        DisasterCategoryPreset category,
        bool includeClassicDisasters = true,
        float? compoundProbabilityOverride = null)
    {
        if (category == DisasterCategoryPreset.Mixed)
            return CreateRandomDisasterSet(seed, intensityPreset, includeClassicDisasters, compoundProbabilityOverride);

        var rng = new Random(seed ^ 0x2468ACE1);
        if (category == DisasterCategoryPreset.Kaiju)
        {
            bool dualKaiju = intensityPreset == DisasterIntensityPreset.AbyssTier4
                || (intensityPreset == DisasterIntensityPreset.HighRiskApocalypse && rng.NextDouble() < 0.48);
            var kaijuMod = new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: dualKaiju) };
            ApplyIntensityPresetToModules(kaijuMod, intensityPreset, seed);
            return kaijuMod;
        }
        if (category == DisasterCategoryPreset.BroadcastSafe && rng.NextDouble() < 0.30)
        {
            // 直播安全包允许 30% 奇幻怪兽出场，其余 70% 走严格过滤后的合规自然灾害
            bool dualKaiju = intensityPreset == DisasterIntensityPreset.AbyssTier4
                || (intensityPreset == DisasterIntensityPreset.HighRiskApocalypse && rng.NextDouble() < 0.45);
            var kaijuMod = new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: dualKaiju) };
            ApplyIntensityPresetToModules(kaijuMod, intensityPreset, seed);
            return kaijuMod;
        }

        bool isCompound = compoundProbabilityOverride.HasValue
            ? rng.NextDouble() < Math.Clamp(compoundProbabilityOverride.Value, 0f, 0.85f)
            : ShouldUseCompoundForPreset(intensityPreset, rng);
        int count = isCompound ? 2 : 1;

        var modules = new List<IDisasterModule>(count);
        var proceduralProfiles = new List<DynamicDisasterProfile>(count);
        var usedProtoIndices = new HashSet<int>();
        var usedClassicIndices = new HashSet<int>();

        double classicChance = intensityPreset is DisasterIntensityPreset.HighRiskApocalypse or DisasterIntensityPreset.AbyssTier4
            ? (isCompound ? 0.20 : 0.12)
            : 0.20;

        for (int i = 0; i < count; i++)
        {
            bool pickClassic = includeClassicDisasters && rng.NextDouble() < classicChance;
            if (pickClassic)
            {
                if (category == DisasterCategoryPreset.Natural && usedClassicIndices.Add(0))
                {
                    modules.Add(new FireDisasterModule());
                    continue;
                }
                if (category == DisasterCategoryPreset.Other)
                {
                    int cIdx = 1 + rng.Next(4); // 1=Plague, 2=Zombie, 3=Alien, 4=War
                    if (usedClassicIndices.Add(cIdx))
                    {
                        modules.Add(cIdx switch
                        {
                            1 => new PlagueDisasterModule(),
                            2 => new ZombieDisasterModule(),
                            3 => new AlienInvasionModule(),
                            _ => new WarBombingModule()
                        });
                        continue;
                    }
                }
            }

            var profile = CreateSingleProceduralProfile(rng, usedProtoIndices, category);
            proceduralProfiles.Add(profile);
        }

        if (proceduralProfiles.Count > 0)
        {
            var calibrated = CalibrateProfilesForPreset(proceduralProfiles, intensityPreset, seed, treatAsCompoundOverride: isCompound);
            for (int i = 0; i < calibrated.Count; i++)
                modules.Add(new ProceduralDisasterModule(calibrated[i], seed + i * 97 + 13));
        }

        var arr = modules.ToArray();
        ApplyIntensityPresetToModules(arr, intensityPreset, seed);
        return arr;
    }

    /// <summary>
    /// 按随机种子生成 1 个或 2 个复合动态随机灾难（保留默认 FullRandom 旧重载以兼容既有测试）
    /// </summary>
    public static IDisasterModule[] CreateRandomDisasterSet(int seed, bool includeClassicDisasters = true, float compoundProbability = 0.35f)
        => CreateRandomDisasterSet(seed, DisasterIntensityPreset.FullRandom, includeClassicDisasters, compoundProbabilityOverride: compoundProbability);

    /// <summary>
    /// 按所选灾难烈度预设（DisasterIntensityPreset）从物理源头生成灾难组合：
    /// - HighRiskApocalypse（Ⅲ~Ⅳ 级）：约 50% 超级单灾（覆幅 78%~95% + 强次生灾害，保留主题纯净度）+ 50% 双灾复合；
    /// - AbyssTier4（固定 Ⅳ 级）：约 50% 灭世超级单灾（覆幅 87%~96% + 强多维联动）+ 50% 灭世双灾复合；
    /// - StandardEvolution（Ⅱ~Ⅳ 级，无 Ⅰ 级）：约 60% 单灾（覆幅 >= 56%）+ 40% 双灾复合；
    /// - FullRandom（Ⅰ~Ⅳ 级）：约 65% 单灾 + 35% 双灾复合，完整覆盖 30%~100% 覆幅光谱。
    /// </summary>
    public static IDisasterModule[] CreateRandomDisasterSet(
        int seed,
        DisasterIntensityPreset intensityPreset,
        bool includeClassicDisasters = true,
        float? compoundProbabilityOverride = null)
    {
        var rng = new Random(seed ^ 0x13579BDF);

        // 24h 自动轮播灾池：给怪兽入侵分配 ~35% 独立权重（Ⅲ 级单兽 / Ⅳ 级互补双兽），其余 65% 与海啸/极寒/地震等交替出现
        if (includeClassicDisasters && !compoundProbabilityOverride.HasValue && rng.NextDouble() < 0.35)
        {
            bool dualKaiju = intensityPreset == DisasterIntensityPreset.AbyssTier4
                || (intensityPreset == DisasterIntensityPreset.HighRiskApocalypse && rng.NextDouble() < 0.48);
            var kaijuMod = new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: dualKaiju) };
            ApplyIntensityPresetToModules(kaijuMod, intensityPreset, seed);
            return kaijuMod;
        }

        bool isCompound = compoundProbabilityOverride.HasValue
            ? rng.NextDouble() < Math.Clamp(compoundProbabilityOverride.Value, 0f, 0.85f)
            : ShouldUseCompoundForPreset(intensityPreset, rng);
        int count = isCompound ? 2 : 1;

        var modules = new List<IDisasterModule>(count);
        var proceduralProfiles = new List<DynamicDisasterProfile>(count);
        var usedProtoIndices = new HashSet<int>();
        var usedClassicIndices = new HashSet<int>();

        // 高危/灭世超级单灾优先采用 22 种多维动态原型（本身涵盖火山/核弹/极寒/大饥荒/丧尸/外星/战争等全谱系且具备 7 维物理联动）
        double classicChance = intensityPreset is DisasterIntensityPreset.HighRiskApocalypse or DisasterIntensityPreset.AbyssTier4
            ? (isCompound ? 0.20 : 0.12)
            : 0.20;

        for (int i = 0; i < count; i++)
        {
            bool pickClassic = includeClassicDisasters && rng.NextDouble() < classicChance;
            if (pickClassic)
            {
                int cIdx = rng.Next(6);
                if (usedClassicIndices.Add(cIdx))
                {
                    modules.Add(cIdx switch
                    {
                        0 => new FireDisasterModule(),
                        1 => new PlagueDisasterModule(),
                        2 => new ZombieDisasterModule(),
                        3 => new AlienInvasionModule(),
                        4 => new WarBombingModule(),
                        _ => new KaijuInvasionModule(seed, dualMode: intensityPreset == DisasterIntensityPreset.AbyssTier4 || (intensityPreset == DisasterIntensityPreset.HighRiskApocalypse && rng.NextDouble() < 0.45))
                    });
                    continue;
                }
            }

            var profile = CreateSingleProceduralProfile(rng, usedProtoIndices);
            proceduralProfiles.Add(profile);
        }

        if (proceduralProfiles.Count > 0)
        {
            var calibrated = CalibrateProfilesForPreset(proceduralProfiles, intensityPreset, seed, treatAsCompoundOverride: isCompound);
            for (int i = 0; i < calibrated.Count; i++)
                modules.Add(new ProceduralDisasterModule(calibrated[i], seed + i * 97 + 13));
        }

        var arr = modules.ToArray();
        ApplyIntensityPresetToModules(arr, intensityPreset, seed);
        return arr;
    }

    /// <summary>
    /// 按烈度预设决定本局是否生成双灾复合（高危末日与灭世深渊严格保持 ~50% 超级单灾 / ~50% 双灾复合，避免全是双灾拼盘）
    /// </summary>
    public static bool ShouldUseCompoundForPreset(DisasterIntensityPreset preset, Random rng)
    {
        double compoundProb = preset switch
        {
            DisasterIntensityPreset.HighRiskApocalypse => 0.50,
            DisasterIntensityPreset.AbyssTier4 => 0.50,
            DisasterIntensityPreset.StandardEvolution => 0.40,
            _ => 0.35
        };
        return rng.NextDouble() < compoundProb;
    }

    /// <summary>
    /// 从物理参数源头校准动态灾难蓝图（同时供程序化随机池与 AI 动态原创灾难复用），
    /// 使最终覆幅、空间形态与 7 维次生联动自然落在目标 CrisisComplexityTier 范围内。
    /// </summary>
    public static List<DynamicDisasterProfile> CalibrateProfilesForPreset(
        IReadOnlyList<DynamicDisasterProfile> profiles,
        DisasterIntensityPreset preset,
        int seed,
        bool? treatAsCompoundOverride = null)
    {
        var list = new List<DynamicDisasterProfile>(profiles.Count);
        if (profiles.Count == 0) return list;
        if (preset == DisasterIntensityPreset.FullRandom)
        {
            list.AddRange(profiles);
            return list;
        }

        var rng = new Random(seed ^ 0x4C2E91);
        bool isCompound = treatAsCompoundOverride ?? (profiles.Count >= 2);
        // 高危末日模式下 Ⅲ 级与 Ⅳ 级均衡分布（约各 50%）
        bool targetTier4 = preset == DisasterIntensityPreset.AbyssTier4
            || (preset == DisasterIntensityPreset.HighRiskApocalypse && rng.NextDouble() < 0.50);

        for (int i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            float cov = p.CoverageRatio;
            var pat = p.CoveragePattern;
            float fire = p.FireHeat;
            float toxic = p.ToxicBio;
            float kinetic = p.KineticShock;
            float thermal = p.ThermalExtreme;
            float emp = p.EmpDisrupt;
            float spoil = p.SupplySpoilage;
            float mutate = p.BioMutation;

            if (preset == DisasterIntensityPreset.StandardEvolution)
            {
                // Ⅱ~Ⅳ 级，无 Ⅰ 级：主灾覆幅至少 0.56
                if (i == 0 && cov < 0.56f)
                    cov = MathF.Round(0.56f + (float)rng.NextDouble() * 0.24f, 2);
            }
            else if (targetTier4)
            {
                // Ⅳ 级灭世天灾：超级单灾（覆幅 87%~96% + 强次生联动 dmgSum >= 2.85）或灭世双灾（主灾覆幅 86%~96%）
                if (i == 0)
                {
                    if (cov < 0.87f)
                        cov = MathF.Round(0.87f + (float)rng.NextDouble() * 0.09f, 2);
                    if (!isCompound && pat is DisasterCoveragePattern.LocalizedCluster or DisasterCoveragePattern.SafeZoneAmbush)
                    {
                        DisasterCoveragePattern[] heavyPatterns =
                        {
                            DisasterCoveragePattern.CitywideBlanket,
                            DisasterCoveragePattern.SweepingFront,
                            DisasterCoveragePattern.PincerEncirclement,
                            DisasterCoveragePattern.ScatteredStrikes
                        };
                        pat = heavyPatterns[rng.Next(heavyPatterns.Length)];
                    }
                    BoostSecondaryDimensions(ref fire, ref toxic, ref kinetic, ref thermal, ref emp, ref spoil, ref mutate, minSixDimSum: 2.90f, rng);
                }
                else
                {
                    if (cov < 0.68f)
                        cov = MathF.Round(0.68f + (float)rng.NextDouble() * 0.22f, 2);
                    BoostSecondaryDimensions(ref fire, ref toxic, ref kinetic, ref thermal, ref emp, ref spoil, ref mutate, minSixDimSum: 2.00f, rng);
                }
            }
            else
            {
                // 高危末日目标 Ⅲ 级：单灾（78%~85% 灭城级超级单灾）或 Ⅲ 级双灾（避免覆幅过大意外越界成纯 Ⅳ 级，但允许高烈度自然涌现）
                if (!isCompound)
                {
                    if (cov < 0.78f || cov >= 0.86f)
                        cov = MathF.Round(0.78f + (float)rng.NextDouble() * 0.07f, 2);
                    if (pat == DisasterCoveragePattern.LocalizedCluster)
                        pat = rng.NextDouble() < 0.5 ? DisasterCoveragePattern.SweepingFront : DisasterCoveragePattern.PincerEncirclement;
                    BoostSecondaryDimensions(ref fire, ref toxic, ref kinetic, ref thermal, ref emp, ref spoil, ref mutate, minSixDimSum: 2.30f, rng);
                }
                else
                {
                    if (i == 0 && cov < 0.65f)
                        cov = MathF.Round(0.65f + (float)rng.NextDouble() * 0.16f, 2);
                    else if (i > 0 && cov < 0.55f)
                        cov = MathF.Round(0.55f + (float)rng.NextDouble() * 0.20f, 2);
                }
            }

            list.Add(new DynamicDisasterProfile
            {
                Name = p.Name,
                Description = p.Description,
                DeathCauseLabel = p.DeathCauseLabel,
                PrecursorHint = p.PrecursorHint,
                CoveragePattern = pat,
                CoverageRatio = MathF.Round(Math.Clamp(cov, 0.30f, 0.98f), 2),
                FireHeat = MathF.Round(Math.Clamp(fire, 0f, 1f), 2),
                ToxicBio = MathF.Round(Math.Clamp(toxic, 0f, 1f), 2),
                KineticShock = MathF.Round(Math.Clamp(kinetic, 0f, 1f), 2),
                ThermalExtreme = MathF.Round(Math.Clamp(thermal, 0f, 1f), 2),
                EmpDisrupt = MathF.Round(Math.Clamp(emp, 0f, 1f), 2),
                SupplySpoilage = MathF.Round(Math.Clamp(spoil, 0f, 1f), 2),
                BioMutation = MathF.Round(Math.Clamp(mutate, 0f, 1f), 2),
                ColorR = p.ColorR,
                ColorG = p.ColorG,
                ColorB = p.ColorB,
                StrikeVfxStyle = p.StrikeVfxStyle,
                GeneratedByLlm = p.GeneratedByLlm
            });
        }

        return list;
    }

    /// <summary>
    /// 对经典灾害模块施加与当前烈度预设一致的真实物理强化（覆幅与持续扩散倍率同步生效，确保所有入口行为统一）
    /// </summary>
    public static void ApplyIntensityPresetToModules(IDisasterModule[] modules, DisasterIntensityPreset preset, int seed)
    {
        if (modules == null || modules.Length == 0 || preset == DisasterIntensityPreset.FullRandom) return;
        var rng = new Random(seed ^ 0x3A91C7);
        bool isCompound = modules.Length >= 2;
        bool wantTier4 = preset == DisasterIntensityPreset.AbyssTier4
            || (preset == DisasterIntensityPreset.HighRiskApocalypse && rng.NextDouble() < 0.50);

        for (int i = 0; i < modules.Length; i++)
        {
            if (modules[i] is ProceduralDisasterModule) continue;

            if (preset == DisasterIntensityPreset.StandardEvolution)
            {
                modules[i].ApplyIntensityBoost(coveragePercent: 64f, intensityMultiplier: 1.05f);
            }
            else if (wantTier4)
            {
                float covPct = isCompound ? (i == 0 ? 88f : 76f) : 90f;
                float mult = isCompound ? (i == 0 ? 1.48f : 1.25f) : 1.62f;
                modules[i].ApplyIntensityBoost(covPct, mult);
            }
            else
            {
                float covPct = isCompound ? 74f : 82f;
                float mult = isCompound ? 1.18f : 1.32f;
                modules[i].ApplyIntensityBoost(covPct, mult);
            }
        }
    }

    private static void BoostSecondaryDimensions(
        ref float fire,
        ref float toxic,
        ref float kinetic,
        ref float thermal,
        ref float emp,
        ref float spoil,
        ref float mutate,
        float minSixDimSum,
        Random rng)
    {
        float Sum6(float f, float tx, float k, float th, float e, float m) => f + tx + k + th + e + m;

        // 先温和放大已有非零次生维度，保持灾种原生主题纯净
        if (fire > 0.05f) fire = MathF.Min(0.98f, fire * 1.18f + 0.08f);
        if (toxic > 0.05f) toxic = MathF.Min(0.98f, toxic * 1.18f + 0.08f);
        if (kinetic > 0.05f) kinetic = MathF.Min(0.98f, kinetic * 1.18f + 0.08f);
        if (thermal > 0.05f) thermal = MathF.Min(0.98f, thermal * 1.18f + 0.08f);
        if (emp > 0.05f) emp = MathF.Min(0.98f, emp * 1.18f + 0.08f);
        if (mutate > 0.05f) mutate = MathF.Min(0.98f, mutate * 1.18f + 0.08f);
        if (spoil > 0.05f) spoil = MathF.Min(0.98f, spoil * 1.15f + 0.08f);

        // 若原有非零维度偏少（例如纯单维极寒/饥荒），按物理因果补充高关联次生效应（断电EMP / 基础设施破坏 / 次生火毒 / 耗粮）
        int guard = 0;
        while (Sum6(fire, toxic, kinetic, thermal, emp, mutate) < minSixDimSum && guard++ < 8)
        {
            if (emp < 0.72f) emp = MathF.Min(0.92f, emp + 0.28f + (float)rng.NextDouble() * 0.14f);
            else if (kinetic < 0.72f) kinetic = MathF.Min(0.92f, kinetic + 0.28f + (float)rng.NextDouble() * 0.14f);
            else if (thermal < 0.72f) thermal = MathF.Min(0.92f, thermal + 0.26f + (float)rng.NextDouble() * 0.14f);
            else if (toxic < 0.72f) toxic = MathF.Min(0.92f, toxic + 0.26f + (float)rng.NextDouble() * 0.14f);
            else fire = MathF.Min(0.95f, fire + 0.28f);
        }
        spoil = MathF.Max(spoil, 0.55f);
    }

    /// <summary>
    /// 仅生成一个随机新灾难蓝图（供外部复用或测试）
    /// </summary>
    public static DynamicDisasterProfile CreateRandomProfile(int seed)
    {
        var rng = new Random(seed ^ 0x62A19C);
        return CreateSingleProceduralProfile(rng, new HashSet<int>());
    }

    private static DynamicDisasterProfile CreateSingleProceduralProfile(Random rng, HashSet<int> usedProtoIndices, DisasterCategoryPreset category = DisasterCategoryPreset.Mixed)
    {
        var eligible = new List<int>(Prototypes.Length);
        for (int i = 0; i < Prototypes.Length; i++)
        {
            bool ok = category switch
            {
                DisasterCategoryPreset.Mixed => true,
                DisasterCategoryPreset.BroadcastSafe =>
                    Prototypes[i].Category == DisasterCategoryPreset.Natural
                    && Live.BroadcastContentGuard.IsBroadcastSafeDisasterTitle(Prototypes[i].Name),
                _ => Prototypes[i].Category == category
            };
            if (ok) eligible.Add(i);
        }
        if (eligible.Count == 0)
        {
            for (int i = 0; i < Prototypes.Length; i++) eligible.Add(i);
        }

        int pIdx = eligible[rng.Next(eligible.Count)];
        int tries = 0;
        while (!usedProtoIndices.Add(pIdx) && tries++ < 12)
            pIdx = eligible[(eligible.IndexOf(pIdx) + 1) % eligible.Count];

        var spec = Prototypes[pIdx];
        return BuildProfileFromSpec(spec, rng);
    }

    private static DynamicDisasterProfile BuildProfileFromSpec(PrototypeSpec spec, Random rng)
    {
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
