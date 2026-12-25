namespace Core.Simulation.Agents;

/// <summary>
/// 确定性 NPC 人口学（性别 / 年龄 / 体型）与中文姓名、细粒度社会职业生成器：
/// - 严格分拆男女姓名库并带适度年代感，避免女性或少年匹配违和称呼；
/// - 职业严格匹配年龄段与性别（例如少年为中学生/体校少年，长者为退休老校长/退休大爷/退休阿姨/老中医等）。
/// </summary>
public static class NpcIdentityGenerator
{
    private static readonly string[] Surnames =
    {
        "陈", "林", "张", "王", "李", "刘", "黄", "赵", "周", "吴",
        "徐", "孙", "胡", "朱", "高", "何", "郭", "马", "罗", "梁",
        "宋", "郑", "谢", "韩", "唐", "冯", "于", "董", "萧", "程",
        "曹", "袁", "邓", "许", "傅", "沈", "曾", "彭", "吕", "苏",
        "卢", "蒋", "蔡", "贾", "丁", "魏", "薛", "叶", "阎", "余",
        "潘", "杜", "戴", "夏", "钟", "汪", "田", "任", "姜", "范",
        "方", "石", "姚", "谭", "廖", "邹", "熊", "金", "陆", "郝",
        "孔", "白", "崔", "康", "毛", "邱", "秦", "江", "史", "顾"
    };

    private static readonly string[] MaleYoungGivenNames =
    {
        "明轩", "浩然", "子豪", "宇航", "俊杰", "文博", "家豪", "致远", "景川", "星河",
        "嘉诚", "天宇", "晨阳", "思远", "知行", "泽宇", "逸飞", "梓宸", "承泽", "云帆",
        "磊", "洋", "杰", "涛", "明", "超", "飞", "鹏", "辉", "峰", "波", "宁", "凯", "亮", "斌", "宇"
    };

    private static readonly string[] MaleSeniorGivenNames =
    {
        "建国", "建军", "德明", "永刚", "振华", "长征", "卫东", "志强", "国强", "伟明",
        "海涛", "晓东", "大勇", "顺发", "永福", "福林", "忠厚", "文忠", "保国", "强", "刚", "勇", "军"
    };

    private static readonly string[] FemaleYoungGivenNames =
    {
        "思琪", "晚晴", "雨桐", "欣怡", "梓涵", "诗涵", "梦琪", "佳怡", "语嫣", "清欢",
        "静怡", "雅婷", "若曦", "安然", "初夏", "知夏", "舒雅", "嘉宁", "明月", "清雅",
        "婉清", "佩珊", "敏", "静", "丽", "琳", "洁", "晴", "欣", "娜", "丹", "雪"
    };

    private static readonly string[] FemaleSeniorGivenNames =
    {
        "秀兰", "桂英", "淑芬", "丽华", "红梅", "晓霞", "翠芳", "玉梅", "玉兰", "素珍",
        "桂珍", "淑华", "春梅", "美华", "秀英", "菊香", "娟", "艳", "芳", "燕", "玲", "梅", "萍", "红", "霞", "莉"
    };

    private static readonly string[] DoctorOccupations =
    {
        "急诊科医生", "外科主任", "社区护士", "疾控研究员", "药剂师"
    };

    private static readonly string[] SeniorDoctorOccupations =
    {
        "老中医", "退休主任医师", "资深药剂师", "老疾控专家"
    };

    private static readonly string[] PoliceOccupations =
    {
        "交警队长", "刑警", "消防指挥员", "社区片警", "特警队员"
    };

    private static readonly string[] EngineerOccupations =
    {
        "结构工程师", "电网调度员", "通信维修工", "退伍工兵", "建筑设计师"
    };

    private static readonly string[] SeniorEngineerOccupations =
    {
        "退休总工程师", "老电网技师", "老建筑设计师", "退休高级钳工"
    };

    private static readonly string[] LeaderOccupations =
    {
        "居委会主任", "公益救援队长", "街道办干事", "业委会主任", "社区志愿队长"
    };

    private static readonly string[] SeniorLeaderOccupations =
    {
        "退休老校长", "居委会老主任", "社区老书记", "业委会老委员"
    };

    private static readonly string[] YouthOccupations =
    {
        "高中生", "初中生", "体校少年", "少年志愿者", "职高学生"
    };

    private static readonly string[] YoungAdultCivilianOccupations =
    {
        "外卖骑手", "网约车司机", "自媒体博主", "程序员", "便利店店员",
        "健身教练", "大学生", "户外领队", "心理咨询师", "财经记者",
        "高中教师", "药店店员", "物业保安", "年轻厨师"
    };

    private static readonly string[] MiddleAgedCivilianOccupations =
    {
        "超市老板", "餐馆老板", "药店老板", "货车司机", "建筑工人",
        "退伍军人", "大学教授", "高中教师", "网约车司机", "物业保安",
        "财经记者", "心理咨询师", "社区商店店主", "汽修师傅"
    };

    private static readonly string[] SeniorMaleCivilianOccupations =
    {
        "退休大爷", "退休老教师", "老年棋友", "退休司机", "社区老门卫", "退休木匠"
    };

    private static readonly string[] SeniorFemaleCivilianOccupations =
    {
        "退休阿姨", "退休女教师", "广场舞领队", "退休裁缝", "社区老街坊", "退休会计"
    };

    /// <summary>
    /// 按随机种子与角色生成完整人口学档案（性别、真实年龄、体型）以及严格匹配的姓名与细粒度职业
    /// </summary>
    public static (string Name, string Occupation, NpcGender Gender, int Age, BodyBuild Build) GenerateWithDemographics(
        Random rng,
        AgentRole role,
        HashSet<string> usedNames)
    {
        // 1. 性别：全人群均衡男女 1:1（警员/工程师按社会现实略微浮动但男女均有）
        double femaleProb = role switch
        {
            AgentRole.Doctor   => 0.56,
            AgentRole.Police   => 0.34,
            AgentRole.Engineer => 0.38,
            _                  => 0.50
        };
        var gender = rng.NextDouble() < femaleProb ? NpcGender.Female : NpcGender.Male;

        // 2. 年龄：专业角色严格成年，市民覆盖 少年(12-17) / 青年(18-34) / 中年(35-54) / 长者(55-74) 四代
        int age = SampleAgeForRole(rng, role);
        var ageGroup = age < 18 ? AgeGroup.Youth
            : age < 35 ? AgeGroup.YoungAdult
            : age < 55 ? AgeGroup.MiddleAged
            : AgeGroup.Senior;

        // 3. 体型：结合角色、年龄与性别自然分布（例如警员/退伍系更易健壮，少年与长者更易纤瘦/匀称）
        var build = SampleBuild(rng, role, gender, ageGroup);

        // 4. 姓名与职业匹配
        string name = GenerateName(rng, gender, ageGroup, usedNames);
        string occupation = PickOccupation(rng, role, gender, ageGroup);

        return (name, occupation, gender, age, build);
    }

    /// <summary>
    /// 保留旧签名向后兼容（按默认人口学生成）
    /// </summary>
    public static (string Name, string Occupation) Generate(Random rng, AgentRole role, HashSet<string> usedNames)
    {
        var (name, occupation, _, _, _) = GenerateWithDemographics(rng, role, usedNames);
        return (name, occupation);
    }

    private static int SampleAgeForRole(Random rng, AgentRole role)
    {
        double r = rng.NextDouble();
        return role switch
        {
            AgentRole.Police => r < 0.55 ? rng.Next(22, 35) : rng.Next(35, 52),
            AgentRole.Doctor => r < 0.35 ? rng.Next(25, 35) : (r < 0.82 ? rng.Next(35, 55) : rng.Next(55, 68)),
            AgentRole.Engineer => r < 0.40 ? rng.Next(24, 35) : (r < 0.85 ? rng.Next(35, 55) : rng.Next(55, 67)),
            AgentRole.CommunityLeader => r < 0.20 ? rng.Next(26, 35) : (r < 0.65 ? rng.Next(35, 55) : rng.Next(55, 70)),
            _ => r switch
            {
                < 0.14 => rng.Next(12, 18), // 14% 少年
                < 0.52 => rng.Next(18, 35), // 38% 青年
                < 0.80 => rng.Next(35, 55), // 28% 中年
                _      => rng.Next(55, 75)  // 20% 长者
            }
        };
    }

    private static BodyBuild SampleBuild(Random rng, AgentRole role, NpcGender gender, AgeGroup ageGroup)
    {
        double r = rng.NextDouble();
        if (role == AgentRole.Police)
            return r < 0.52 ? BodyBuild.Athletic : (r < 0.84 ? BodyBuild.Average : BodyBuild.Stocky);

        return ageGroup switch
        {
            AgeGroup.Youth => r < 0.50 ? BodyBuild.Slim : (r < 0.85 ? BodyBuild.Average : BodyBuild.Athletic),
            AgeGroup.Senior => r < 0.42 ? BodyBuild.Slim : (r < 0.78 ? BodyBuild.Average : (r < 0.94 ? BodyBuild.Stocky : BodyBuild.Athletic)),
            AgeGroup.YoungAdult => gender == NpcGender.Male
                ? (r < 0.22 ? BodyBuild.Slim : (r < 0.56 ? BodyBuild.Average : (r < 0.86 ? BodyBuild.Athletic : BodyBuild.Stocky)))
                : (r < 0.36 ? BodyBuild.Slim : (r < 0.78 ? BodyBuild.Average : (r < 0.93 ? BodyBuild.Athletic : BodyBuild.Stocky))),
            _ => gender == NpcGender.Male
                ? (r < 0.16 ? BodyBuild.Slim : (r < 0.50 ? BodyBuild.Average : (r < 0.74 ? BodyBuild.Athletic : BodyBuild.Stocky)))
                : (r < 0.26 ? BodyBuild.Slim : (r < 0.70 ? BodyBuild.Average : (r < 0.84 ? BodyBuild.Athletic : BodyBuild.Stocky)))
        };
    }

    private static string GenerateName(Random rng, NpcGender gender, AgeGroup ageGroup, HashSet<string> usedNames)
    {
        string[] primaryPool;
        string[] secondaryPool;
        if (gender == NpcGender.Female)
        {
            bool useSeniorStyle = ageGroup == AgeGroup.Senior || (ageGroup == AgeGroup.MiddleAged && rng.NextDouble() < 0.40);
            primaryPool = useSeniorStyle ? FemaleSeniorGivenNames : FemaleYoungGivenNames;
            secondaryPool = useSeniorStyle ? FemaleYoungGivenNames : FemaleSeniorGivenNames;
        }
        else
        {
            bool useSeniorStyle = ageGroup == AgeGroup.Senior || (ageGroup == AgeGroup.MiddleAged && rng.NextDouble() < 0.45);
            primaryPool = useSeniorStyle ? MaleSeniorGivenNames : MaleYoungGivenNames;
            secondaryPool = useSeniorStyle ? MaleYoungGivenNames : MaleSeniorGivenNames;
        }

        for (int attempt = 0; attempt < 28; attempt++)
        {
            var pool = attempt < 18 ? primaryPool : secondaryPool;
            string candidate = Surnames[rng.Next(Surnames.Length)] + pool[rng.Next(pool.Length)];
            if (usedNames.Add(candidate))
                return candidate;
        }

        string baseName = Surnames[rng.Next(Surnames.Length)] + primaryPool[rng.Next(primaryPool.Length)];
        int suffix = 2;
        while (!usedNames.Add($"{baseName}{suffix}")) suffix++;
        return $"{baseName}{suffix}";
    }

    private static string PickOccupation(Random rng, AgentRole role, NpcGender gender, AgeGroup ageGroup)
    {
        if (ageGroup == AgeGroup.Youth)
            return YouthOccupations[rng.Next(YouthOccupations.Length)];

        if (ageGroup == AgeGroup.Senior)
        {
            return role switch
            {
                AgentRole.Doctor          => SeniorDoctorOccupations[rng.Next(SeniorDoctorOccupations.Length)],
                AgentRole.Engineer        => SeniorEngineerOccupations[rng.Next(SeniorEngineerOccupations.Length)],
                AgentRole.CommunityLeader => SeniorLeaderOccupations[rng.Next(SeniorLeaderOccupations.Length)],
                AgentRole.Police          => "退休老民警",
                _                         => gender == NpcGender.Female
                    ? SeniorFemaleCivilianOccupations[rng.Next(SeniorFemaleCivilianOccupations.Length)]
                    : SeniorMaleCivilianOccupations[rng.Next(SeniorMaleCivilianOccupations.Length)]
            };
        }

        return role switch
        {
            AgentRole.Doctor          => DoctorOccupations[rng.Next(DoctorOccupations.Length)],
            AgentRole.Police          => PoliceOccupations[rng.Next(PoliceOccupations.Length)],
            AgentRole.Engineer        => EngineerOccupations[rng.Next(EngineerOccupations.Length)],
            AgentRole.CommunityLeader => LeaderOccupations[rng.Next(LeaderOccupations.Length)],
            _                         => ageGroup == AgeGroup.YoungAdult
                ? YoungAdultCivilianOccupations[rng.Next(YoungAdultCivilianOccupations.Length)]
                : MiddleAgedCivilianOccupations[rng.Next(MiddleAgedCivilianOccupations.Length)]
        };
    }

    /// <summary>
    /// 用于兼容旧版持久化老兵 JSON（未存性别/年龄字段时根据名字和职业温和推回合理默认值）
    /// </summary>
    public static (NpcGender Gender, int Age, BodyBuild Build) InferFallbackDemographics(string name, string occupation, AgentRole role, Random rng)
    {
        bool looksFemale = false;
        if (!string.IsNullOrEmpty(name))
        {
            foreach (string fn in FemaleYoungGivenNames)
                if (name.EndsWith(fn, StringComparison.Ordinal)) { looksFemale = true; break; }
            if (!looksFemale)
            {
                foreach (string fn in FemaleSeniorGivenNames)
                    if (name.EndsWith(fn, StringComparison.Ordinal)) { looksFemale = true; break; }
            }
        }
        if (occupation.Contains("阿姨", StringComparison.Ordinal) || occupation.Contains("护士", StringComparison.Ordinal) || occupation.Contains("女", StringComparison.Ordinal))
            looksFemale = true;
        else if (occupation.Contains("大爷", StringComparison.Ordinal))
            looksFemale = false;

        var gender = looksFemale ? NpcGender.Female : NpcGender.Male;

        int age;
        if (occupation.Contains("退休", StringComparison.Ordinal) || occupation.Contains("大爷", StringComparison.Ordinal) || occupation.Contains("阿姨", StringComparison.Ordinal) || occupation.Contains("老", StringComparison.Ordinal))
            age = rng.Next(58, 72);
        else if (occupation.Contains("高中生", StringComparison.Ordinal) || occupation.Contains("初中生", StringComparison.Ordinal) || occupation.Contains("少年", StringComparison.Ordinal))
            age = rng.Next(13, 17);
        else if (occupation.Contains("大学生", StringComparison.Ordinal))
            age = rng.Next(19, 23);
        else
            age = SampleAgeForRole(rng, role == AgentRole.Civilian ? AgentRole.Engineer : role);

        var ageGroup = age < 18 ? AgeGroup.Youth : age < 35 ? AgeGroup.YoungAdult : age < 55 ? AgeGroup.MiddleAged : AgeGroup.Senior;
        var build = SampleBuild(rng, role, gender, ageGroup);
        return (gender, age, build);
    }
}
