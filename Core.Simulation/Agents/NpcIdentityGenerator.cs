namespace Core.Simulation.Agents;

/// <summary>
/// 确定性 NPC 中文随机姓名与细粒度社会职业身份生成器（同种子可复现，3,000 人规模下高区分度）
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

    private static readonly string[] GivenNames =
    {
        "志强", "建国", "明轩", "浩然", "子豪", "宇航", "俊杰", "文博", "家豪", "致远",
        "景川", "星河", "嘉诚", "天宇", "晨阳", "思远", "海涛", "国强", "伟明", "晓东",
        "建军", "德明", "永刚", "振华", "长征", "大勇", "阿强", "顺发", "铁柱", "卫东",
        "思琪", "晚晴", "雨桐", "欣怡", "梓涵", "诗涵", "梦琪", "佳怡", "语嫣", "清欢",
        "秀兰", "桂英", "淑芬", "丽华", "红梅", "静怡", "雅婷", "小燕", "敏敏", "晓霞",
        "若曦", "安然", "初夏", "知夏", "舒雅", "嘉宁", "明月", "清雅", "婉清", "佩珊",
        "磊", "洋", "勇", "军", "杰", "涛", "明", "超", "强", "刚",
        "敏", "静", "丽", "娟", "艳", "芳", "燕", "玲", "娜", "丹",
        "飞", "鹏", "辉", "峰", "波", "宁", "凯", "亮", "斌", "宇",
        "雪", "梅", "琳", "洁", "萍", "红", "霞", "莉", "晴", "欣"
    };

    private static readonly string[] DoctorOccupations =
    {
        "急诊科医生", "外科主任", "社区护士", "疾控研究员", "药剂师"
    };

    private static readonly string[] PoliceOccupations =
    {
        "交警队长", "刑警", "消防指挥员", "社区片警", "特警队员"
    };

    private static readonly string[] EngineerOccupations =
    {
        "结构工程师", "电网调度员", "通信维修工", "退伍工兵", "建筑设计师"
    };

    private static readonly string[] LeaderOccupations =
    {
        "居委会主任", "公益救援队长", "退休老校长", "街道办干事", "业委会主任"
    };

    private static readonly string[] CivilianOccupations =
    {
        "外卖骑手", "网约车司机", "超市老板", "自媒体博主", "程序员",
        "高中教师", "便利店店员", "健身教练", "建筑工人", "退休大爷",
        "财经记者", "大学教授", "餐馆老板", "退伍军人", "药店老板",
        "户外领队", "物业保安", "心理咨询师", "货车司机", "大学生"
    };

    /// <summary>
    /// 按随机种子与基础角色生成不重名的中文姓名及匹配的细粒度职业身份
    /// </summary>
    public static (string Name, string Occupation) Generate(Random rng, AgentRole role, HashSet<string> usedNames)
    {
        string name = string.Empty;
        for (int attempt = 0; attempt < 24; attempt++)
        {
            string candidate = Surnames[rng.Next(Surnames.Length)] + GivenNames[rng.Next(GivenNames.Length)];
            if (usedNames.Add(candidate))
            {
                name = candidate;
                break;
            }
        }

        if (string.IsNullOrEmpty(name))
        {
            string baseName = Surnames[rng.Next(Surnames.Length)] + GivenNames[rng.Next(GivenNames.Length)];
            int suffix = 2;
            while (!usedNames.Add($"{baseName}{suffix}")) suffix++;
            name = $"{baseName}{suffix}";
        }

        string occupation = role switch
        {
            AgentRole.Doctor          => DoctorOccupations[rng.Next(DoctorOccupations.Length)],
            AgentRole.Police          => PoliceOccupations[rng.Next(PoliceOccupations.Length)],
            AgentRole.Engineer        => EngineerOccupations[rng.Next(EngineerOccupations.Length)],
            AgentRole.CommunityLeader => LeaderOccupations[rng.Next(LeaderOccupations.Length)],
            _                         => CivilianOccupations[rng.Next(CivilianOccupations.Length)]
        };

        return (name, occupation);
    }
}
