using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;

namespace Core.Simulation.Analytics;

/// <summary>
/// 跨轮次保留记忆的幸存老兵档案：下一轮重开时原样回归（保留姓名、职业、性格、人格与压缩后的前世生死记忆）
/// </summary>
public sealed class VeteranSurvivorRecord
{
    public string Name { get; set; } = string.Empty;
    public AgentRole Role { get; set; }
    public string Occupation { get; set; } = "市民";
    public NpcGender Gender { get; set; } = NpcGender.Male;
    public int Age { get; set; } // <=0 代表旧版档案，复生时自动安全推断
    public BodyBuild Build { get; set; } = BodyBuild.Average;
    public string PersonaBio { get; set; } = string.Empty;

    public float RiskAversion { get; set; }
    public float Conformity { get; set; }
    public float Altruism { get; set; }
    public float AuthorityTrust { get; set; }
    public float Skepticism { get; set; }
    public float Resilience { get; set; }

    public int SurvivedRounds { get; set; }
    public string SponsorTitle { get; set; } = string.Empty;
    public string SponsorNickname { get; set; } = string.Empty;
    public int TotalToolsCrafted { get; set; }
    public string BestToolHint { get; set; } = string.Empty;
    public string LastSurvivalStyle { get; set; } = string.Empty;
    public List<string> SurvivedDisasters { get; set; } = new();
    /// <summary>
    /// 保留给下一轮 AI 大脑的前世核心生存记忆（最多 3 条滚动压缩，确保不膨胀 8K 上下文）
    /// </summary>
    public List<string> CarryoverMemories { get; set; } = new();
    /// <summary>
    /// 保留给下一轮的个人抗灾学习心得（硬上限 2 条，复生后即可直接运用或传授给新人）
    /// </summary>
    public List<string> PersonalInsights { get; set; } = new();

    public AgentTraits ToTraits() => new()
    {
        RiskAversion = RiskAversion,
        Conformity = Conformity,
        Altruism = Altruism,
        AuthorityTrust = AuthorityTrust,
        Skepticism = Skepticism,
        Resilience = Resilience
    };
}

/// <summary>
/// 每一轮灾难实验的演化统计快照（用于回答“经过多少轮、用什么方式存活人数最多”）
/// </summary>
public sealed class GenerationRunMetric
{
    public int GenerationNumber { get; set; }
    public string FinishedAtUtc { get; set; } = string.Empty;
    public int Seed { get; set; }
    public string DisasterType { get; set; } = string.Empty;
    public int TotalPopulation { get; set; }
    public int Survivors { get; set; }
    public float SurvivalRatePercent { get; set; }
    public int SafeZoneSurvivors { get; set; }

    public int VeteranStartCount { get; set; }
    public int VeteranSurvivors { get; set; }
    public int NewcomerStartCount { get; set; }
    public int NewcomerSurvivors { get; set; }

    public int SoloTotal { get; set; }
    public int SoloSurvivors { get; set; }
    public int FactionTotal { get; set; }
    public int FactionSurvivors { get; set; }

    public int ScholarTotal { get; set; }
    public int ScholarSurvivors { get; set; }
    public int ToolUserTotal { get; set; }
    public int ToolUserSurvivors { get; set; }

    public int ActiveKolCount { get; set; }
    public int AlliancesCount { get; set; }
    public int SabotagesCount { get; set; }
    public bool WasDisasterAverted { get; set; }
    public string WinningMethodNote { get; set; } = string.Empty;
}

public sealed record StrategySurvivalStat(
    string Label,
    int TotalSurvivors,
    int TotalSamples,
    float AvgSurvivalRatePercent);

public sealed record CrossGenerationAnalysis(
    int CompletedRounds,
    int CurrentActiveVeterans,
    GenerationRunMetric? BestRun,
    float LatestSurvivalRate,
    float FirstRoundSurvivalRate,
    IReadOnlyList<StrategySurvivalStat> StrategyRankings,
    string ConclusionSummary);

internal sealed class LineagePersistenceModel
{
    public int CompletedGenerations { get; set; }
    public List<VeteranSurvivorRecord> ActiveVeterans { get; set; } = new();
    public List<GenerationRunMetric> History { get; set; } = new();
}

/// <summary>
/// 跨轮次幸存者代际传承与多轮演化分析仓库（持久化至 SurvivorLineage.json）：
/// - 每局结束后将幸存者及其学习记忆封存，下一轮自动回归并由新人补满总人口；
/// - 跨多轮统计“经过多少轮存活率最高”以及“单干 / 抱团 / 资料馆学习 / 自造工具 / 老兵经验”哪种方式存活最多！
/// </summary>
public sealed class SurvivorLineageStore
{
    private const int MaxHistoryRuns = 40;
    private const int MaxCarryoverMemoriesPerVeteran = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _sync = new();
    private int _completedGenerations;
    private readonly List<VeteranSurvivorRecord> _activeVeterans = new();
    private readonly List<GenerationRunMetric> _history = new();

    public string? StoragePath { get; private set; }

    public int CompletedGenerations { get { lock (_sync) return _completedGenerations; } }
    public int NextGenerationNumber { get { lock (_sync) return _completedGenerations + 1; } }
    public int ActiveVeteranCount { get { lock (_sync) return _activeVeterans.Count; } }

    public IReadOnlyList<VeteranSurvivorRecord> GetActiveVeteransSnapshot()
    {
        lock (_sync) return _activeVeterans.ToList();
    }

    public IReadOnlyList<GenerationRunMetric> GetHistorySnapshot()
    {
        lock (_sync) return _history.ToList();
    }

    public static SurvivorLineageStore LoadOrCreate(string storagePath)
    {
        var store = new SurvivorLineageStore { StoragePath = storagePath };
        try
        {
            if (File.Exists(storagePath))
            {
                string json = File.ReadAllText(storagePath, Encoding.UTF8);
                var data = JsonSerializer.Deserialize<LineagePersistenceModel>(json, JsonOptions);
                if (data != null)
                {
                    lock (store._sync)
                    {
                        store._completedGenerations = Math.Max(0, data.CompletedGenerations);
                        store._activeVeterans.Clear();
                        if (data.ActiveVeterans != null)
                            store._activeVeterans.AddRange(data.ActiveVeterans.Where(v => v != null && !string.IsNullOrWhiteSpace(v.Name)));
                        store._history.Clear();
                        if (data.History != null)
                            store._history.AddRange(data.History.Where(h => h != null));
                    }
                }
            }
        }
        catch (IOException)
        {
            // 文件不可读时以初代全新空传承启动
        }
        catch (JsonException)
        {
            // JSON 损坏时自动重置为空传承
        }

        return store;
    }

    public void SaveToDisk()
    {
        if (string.IsNullOrWhiteSpace(StoragePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(StoragePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string json;
            lock (_sync)
            {
                var model = new LineagePersistenceModel
                {
                    CompletedGenerations = _completedGenerations,
                    ActiveVeterans = _activeVeterans,
                    History = _history
                };
                json = JsonSerializer.Serialize(model, JsonOptions);
            }
            File.WriteAllText(StoragePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (IOException)
        {
            // 磁盘只读或临时占用时静默跳过
        }
    }

    /// <summary>
    /// 清空全部老兵传承与历史轮次，从第 1 轮全新一代重新做对照实验
    /// </summary>
    public void ResetAllLineage()
    {
        lock (_sync)
        {
            _completedGenerations = 0;
            _activeVeterans.Clear();
            _history.Clear();
            SaveToDisk();
        }
    }

    /// <summary>
    /// 单局终局结算：封存全部幸存者的学习记忆供下一轮回归，并归档本轮多维度存活指标
    /// </summary>
    public GenerationRunMetric RecordCompletedRun(SimulationEngine engine, SurvivalReport report)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(report);

        var agents = engine.Agents;
        string disaster = string.IsNullOrWhiteSpace(report.DisasterSummary) ? engine.GetDisasterSummary() : report.DisasterSummary;

        lock (_sync)
        {
            _completedGenerations++;
            int genNum = _completedGenerations;

            int vetStart = 0, vetAlive = 0, newStart = 0, newAlive = 0;
            int soloTotal = 0, soloAlive = 0, facTotal = 0, facAlive = 0;
            int scholarTotal = 0, scholarAlive = 0, toolTotal = 0, toolAlive = 0;
            int kols = 0;

            var nextVeterans = new List<VeteranSurvivorRecord>(report.Survivors);

            for (int i = 0; i < agents.Count; i++)
            {
                var a = agents[i];
                bool isVet = a.SurvivedGenerations > 0;
                bool inFaction = a.IsKol || a.FollowingKolId != null;
                bool studied = a.HasStudiedArchive;
                bool hadTool = a.EquippedTool != null || a.ToolsCraftedCount > 0 || a.ToolSavesCount > 0;

                if (isVet) { vetStart++; if (a.IsAlive) vetAlive++; }
                else { newStart++; if (a.IsAlive) newAlive++; }

                if (inFaction) { facTotal++; if (a.IsAlive) facAlive++; }
                else { soloTotal++; if (a.IsAlive) soloAlive++; }

                if (studied) { scholarTotal++; if (a.IsAlive) scholarAlive++; }
                if (hadTool) { toolTotal++; if (a.IsAlive) toolAlive++; }
                if (a.IsKol) kols++;

                if (a.IsAlive)
                    nextVeterans.Add(BuildVeteranRecord(a, agents, genNum, disaster, engine.EndState == SimulationEndState.DisasterAvertedVictory));
            }

            // 优先按存活世数与是否抵达安全区排序，保证高经验老兵始终保留在前列；
            // 同时自然保留至少 30% 新人更替名额（最多保留 70% 老兵），避免全员生还后下一轮变成“50老兵+0新人”失去新变量
            nextVeterans.Sort(static (a, b) =>
            {
                int cmp = b.SurvivedRounds.CompareTo(a.SurvivedRounds);
                return cmp != 0 ? cmp : b.TotalToolsCrafted.CompareTo(a.TotalToolsCrafted);
            });
            int maxVeteransToCarry = Math.Max(1, (int)MathF.Floor(agents.Count * 0.70f));
            if (nextVeterans.Count > maxVeteransToCarry)
                nextVeterans.RemoveRange(maxVeteransToCarry, nextVeterans.Count - maxVeteransToCarry);

            _activeVeterans.Clear();
            _activeVeterans.AddRange(nextVeterans);

            bool wasAverted = engine.EndState == SimulationEndState.DisasterAvertedVictory;
            string winMethod = wasAverted
                ? $"协作破局(灾前化解 100%, {report.Survivors}/{report.TotalPopulation})"
                : DetermineRoundWinningMethod(
                    vetStart, vetAlive, newStart, newAlive,
                    facTotal, facAlive, soloTotal, soloAlive,
                    scholarTotal, scholarAlive, toolTotal, toolAlive);

            var metric = new GenerationRunMetric
            {
                GenerationNumber = genNum,
                FinishedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                Seed = report.Seed,
                DisasterType = disaster,
                TotalPopulation = report.TotalPopulation,
                Survivors = report.Survivors,
                SurvivalRatePercent = MathF.Round(report.SurvivalRatePercent, 1),
                SafeZoneSurvivors = report.SafeZoneSurvivors,
                VeteranStartCount = vetStart,
                VeteranSurvivors = vetAlive,
                NewcomerStartCount = newStart,
                NewcomerSurvivors = newAlive,
                SoloTotal = soloTotal,
                SoloSurvivors = soloAlive,
                FactionTotal = facTotal,
                FactionSurvivors = facAlive,
                ScholarTotal = scholarTotal,
                ScholarSurvivors = scholarAlive,
                ToolUserTotal = toolTotal,
                ToolUserSurvivors = toolAlive,
                ActiveKolCount = kols,
                AlliancesCount = report.TotalAlliances,
                SabotagesCount = report.TotalSabotages,
                WasDisasterAverted = wasAverted,
                WinningMethodNote = winMethod
            };

            _history.Add(metric);
            if (_history.Count > MaxHistoryRuns)
                _history.RemoveRange(0, _history.Count - MaxHistoryRuns);

            SaveToDisk();
            return metric;
        }
    }

    /// <summary>
    /// 跨多轮聚合分析：直接回答“经过多少轮存活最多”以及“用什么方式存活下来的人最多”
    /// </summary>
    public CrossGenerationAnalysis BuildCrossGenerationAnalysis()
    {
        lock (_sync)
        {
            if (_history.Count == 0)
            {
                return new CrossGenerationAnalysis(
                    CompletedRounds: 0,
                    CurrentActiveVeterans: _activeVeterans.Count,
                    BestRun: null,
                    LatestSurvivalRate: 0f,
                    FirstRoundSurvivalRate: 0f,
                    StrategyRankings: Array.Empty<StrategySurvivalStat>(),
                    ConclusionSummary: "尚无已完成轮次。跑完第 1 轮后幸存者将保留记忆进入第 2 轮，并逐步统计出存活率最高的演化轮次与最优自救方式。");
            }

            var best = _history
                .OrderByDescending(h => h.SurvivalRatePercent)
                .ThenByDescending(h => h.Survivors)
                .First();

            int vetS = 0, vetT = 0, newS = 0, newT = 0;
            int facS = 0, facT = 0, soloS = 0, soloT = 0;
            int schS = 0, schT = 0, toolS = 0, toolT = 0;

            for (int i = 0; i < _history.Count; i++)
            {
                var h = _history[i];
                // 灾前化解局属于全城共享的预防胜利，不混入灾中单干/抱团胜率对比，避免扭曲跨轮策略统计
                if (h.WasDisasterAverted) continue;
                vetS += h.VeteranSurvivors; vetT += h.VeteranStartCount;
                newS += h.NewcomerSurvivors; newT += h.NewcomerStartCount;
                facS += h.FactionSurvivors; facT += h.FactionTotal;
                soloS += h.SoloSurvivors; soloT += h.SoloTotal;
                schS += h.ScholarSurvivors; schT += h.ScholarTotal;
                toolS += h.ToolUserSurvivors; toolT += h.ToolUserTotal;
            }

            var rankings = new List<StrategySurvivalStat>(6);
            void AddStat(string label, int s, int t)
            {
                if (t <= 0) return;
                rankings.Add(new StrategySurvivalStat(label, s, t, MathF.Round(s * 100f / t, 1)));
            }

            AddStat("📚 进资料馆研读历代案例", schS, schT);
            AddStat("🛠️ 持有/使用自制抗灾工具", toolS, toolT);
            AddStat("🏅 保留前世记忆的跨世老兵", vetS, vetT);
            AddStat("👑 派系抱团(KOL与追随者)", facS, facT);
            AddStat("🚶 单打独斗(独立求生者)", soloS, soloT);
            AddStat("🌱 无记忆本轮新人", newS, newT);

            rankings.Sort(static (a, b) => b.AvgSurvivalRatePercent.CompareTo(a.AvgSurvivalRatePercent));

            float firstRate = _history[0].SurvivalRatePercent;
            float latestRate = _history[^1].SurvivalRatePercent;
            string topStrategy = rankings.Count > 0
                ? $"【{rankings[0].Label}】平均存活率最高（{rankings[0].AvgSurvivalRatePercent:F1}%，{rankings[0].TotalSurvivors}/{rankings[0].TotalSamples}人次）"
                : "样本积累中";

            string deltaStr = _history.Count >= 2
                ? $"（较首轮 {(latestRate - firstRate):+0.0;-0.0;0.0}%）"
                : string.Empty;

            string conclusion =
                $"已演化 {_history.Count} 轮：最高存活出现在第 {best.GenerationNumber} 轮（{best.DisasterType} · {best.SurvivalRatePercent:F1}%，{best.Survivors}/{best.TotalPopulation}人生还）；" +
                $"最新第 {_history[^1].GenerationNumber} 轮存活 {latestRate:F1}%{deltaStr}。" +
                $"跨轮次实测最优自救方式：{topStrategy}。";

            return new CrossGenerationAnalysis(
                CompletedRounds: _history.Count,
                CurrentActiveVeterans: _activeVeterans.Count,
                BestRun: best,
                LatestSurvivalRate: latestRate,
                FirstRoundSurvivalRate: firstRate,
                StrategyRankings: rankings,
                ConclusionSummary: conclusion);
        }
    }

    private static VeteranSurvivorRecord BuildVeteranRecord(
        NPCAgent agent,
        IReadOnlyList<NPCAgent> allAgents,
        int completedGenNumber,
        string disaster,
        bool wasDisasterAverted = false)
    {
        string style;
        if (agent.IsKol)
            style = $"作为【{KolSystem.GetKolDoctrineTitle(agent)}】领袖带队";
        else if (agent.FollowingKolId is int kid && kid >= 0 && kid < allAgents.Count)
            style = $"加入{allAgents[kid].Name}【{KolSystem.GetKolDoctrineTitle(allAgents[kid])}】抱团";
        else
            style = "独立求生";

        string locPart = wasDisasterAverted
            ? "参与灾前协作破局，成功阻止灾变爆发"
            : (agent.InSafeZone ? "成功撤抵北山安全区" : "在城区/野外撑过灾期");
        string toolPart = agent.EquippedTool != null ? $"并靠自制【{agent.EquippedTool.Name}】护身" : string.Empty;
        string studyPart = agent.HasStudiedArchive ? "且去资料馆查过案例" : string.Empty;
        string lesson = $"[第{completedGenNumber}轮·{disaster}幸存] {style}{studyPart}{toolPart}，{locPart}（余粮{agent.SuppliesDays:F1}天）";

        var carry = new List<string>(MaxCarryoverMemoriesPerVeteran);
        carry.Add(lesson);

        // 保留前世已有跨世教训（最多再补 2 条，滚动淘汰最早世次防止膨胀）
        for (int i = 0; i < agent.VeteranLessons.Count && carry.Count < MaxCarryoverMemoriesPerVeteran; i++)
        {
            if (!string.IsNullOrWhiteSpace(agent.VeteranLessons[i]))
                carry.Add(agent.VeteranLessons[i]);
        }

        // 若还有空位，优先封存本轮提炼出的个人学习心得，其次补充一条刻骨铭心的个人记忆
        if (carry.Count < MaxCarryoverMemoriesPerVeteran && agent.PersonalInsights.Count > 0)
        {
            string topIns = agent.PersonalInsights[0];
            if (topIns.Length > 34) topIns = topIns[..34];
            carry.Add($"[心得] {topIns}");
        }
        else if (carry.Count < MaxCarryoverMemoriesPerVeteran && agent.Memories.Count > 0)
        {
            string topMem = agent.Memories[0].Summary;
            if (topMem.Length > 34) topMem = topMem[..34];
            carry.Add($"[亲历] {topMem}");
        }

        var insightsCopy = new List<string>(2);
        for (int i = 0; i < agent.PersonalInsights.Count && insightsCopy.Count < 2; i++)
        {
            string clean = NPCAgent.NormalizeInsightText(agent.PersonalInsights[i]);
            if (clean.Length < 4) continue;
            bool dup = false;
            for (int j = 0; j < insightsCopy.Count; j++)
            {
                if (NPCAgent.AreInsightsTooSimilar(insightsCopy[j], clean)) { dup = true; break; }
            }
            if (!dup) insightsCopy.Add(clean);
        }

        var disasters = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(disaster)) disasters.Add(disaster);

        string toolHint = agent.EquippedTool != null
            ? $"{agent.EquippedTool.Name}({agent.EquippedTool.GetPrimaryEffectTag()})"
            : agent.VeteranBestToolHint;

        return new VeteranSurvivorRecord
        {
            Name = agent.Name,
            Role = agent.Role,
            Occupation = agent.Occupation,
            Gender = agent.Gender,
            Age = agent.Age,
            Build = agent.Build,
            PersonaBio = agent.PersonaBio,
            RiskAversion = agent.Traits.RiskAversion,
            Conformity = agent.Traits.Conformity,
            Altruism = agent.Traits.Altruism,
            AuthorityTrust = agent.Traits.AuthorityTrust,
            Skepticism = agent.Traits.Skepticism,
            Resilience = agent.Traits.Resilience,
            SurvivedRounds = agent.SurvivedGenerations + 1,
            SponsorTitle = agent.SponsorTitle,
            SponsorNickname = agent.SponsorNickname,
            TotalToolsCrafted = agent.ToolsCraftedCount,
            BestToolHint = toolHint,
            LastSurvivalStyle = style,
            SurvivedDisasters = disasters,
            CarryoverMemories = carry,
            PersonalInsights = insightsCopy
        };
    }

    private static string DetermineRoundWinningMethod(
        int vetStart, int vetAlive, int newStart, int newAlive,
        int facTotal, int facAlive, int soloTotal, int soloAlive,
        int schTotal, int schAlive, int toolTotal, int toolAlive)
    {
        var candidates = new List<(string Name, float Rate, int Alive, int Total)>();
        void TryAdd(string name, int a, int t)
        {
            if (t > 0) candidates.Add((name, a * 100f / t, a, t));
        }

        TryAdd("进资料馆学习", schAlive, schTotal);
        TryAdd("自造工具护身", toolAlive, toolTotal);
        TryAdd("跨世老兵经验", vetAlive, vetStart);
        TryAdd("派系抱团", facAlive, facTotal);
        TryAdd("单打独斗", soloAlive, soloTotal);
        TryAdd("新人自救", newAlive, newStart);

        if (candidates.Count == 0) return "无有效样本";
        candidates.Sort(static (x, y) =>
        {
            int c = y.Rate.CompareTo(x.Rate);
            return c != 0 ? c : y.Alive.CompareTo(x.Alive);
        });

        var top = candidates[0];
        return $"{top.Name}({top.Rate:F0}%, {top.Alive}/{top.Total})";
    }
}
