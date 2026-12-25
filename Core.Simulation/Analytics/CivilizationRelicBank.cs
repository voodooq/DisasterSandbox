using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Simulation.Agents;

namespace Core.Simulation.Analytics;

/// <summary>
/// 绝境 NPC 自主选择的 4 类物理留痕载体
/// </summary>
public enum RelicCarrierType : byte
{
    SiteInscription = 0, // 原址刻字 / 随身遗物：零门槛，但抗毁最弱、风化最快
    ShelterCapsule = 1,  // 掩体密封盒 / 深层刻石：需身处防空洞/掩体/加固建筑，抗火/毒/EMP/寒，怕高强度塌陷/熔岩
    RadioBeacon = 2,     // 循环无线电信标：需高地/信号塔附近或电子工程工具，大半径电波截获，极怕 EMP/雷暴/轨道打击
    EntrustedNote = 3    // 托付手记 / 遗言：需 15m 内有其他存活 NPC；受托人逃生/生还则 100% 完整入库，遇难则原地降级落地
}

/// <summary>
/// AI 自主决策提交的物理留痕指令
/// </summary>
public sealed record LegacyActionOrder(
    RelicCarrierType CarrierType,
    string Message,
    int? EntrustTargetNpcId = null);

/// <summary>
/// 遗物所在物理网格在整场灾难中承受的四维峰值强度（0.0 ~ 1.0+）
/// </summary>
public sealed class HazardExposureProfile
{
    public float PeakHeat { get; set; }     // 火焰 / 熔岩 / 高温灼烧
    public float PeakToxicity { get; set; } // 毒雾 / 孢子 / 腐蚀 / 病原
    public float PeakEmp { get; set; }      // EMP / 强雷暴 / 电磁脉冲 / 轨道电磁
    public float PeakKinetic { get; set; }  // 塌陷 / 地裂 / 轰炸冲击波 / 陨石动能

    public void RecordSample(float heat, float toxicity, float emp, float kinetic)
    {
        if (heat > PeakHeat) PeakHeat = heat;
        if (toxicity > PeakToxicity) PeakToxicity = toxicity;
        if (emp > PeakEmp) PeakEmp = emp;
        if (kinetic > PeakKinetic) PeakKinetic = kinetic;
    }

    public string GetDominantTraceTag()
    {
        float max = MathF.Max(MathF.Max(PeakHeat, PeakToxicity), MathF.Max(PeakEmp, PeakKinetic));
        if (max <= 0.05f) return "[风化缺字]";
        if (PeakEmp >= max) return "[电波滋啦中断]";
        if (PeakKinetic >= max) return "[碎石压损]";
        if (PeakHeat >= max) return "[焦黑无法辨认]";
        return "[锈蚀缺字]";
    }
}

/// <summary>
/// 跨世代存世物理遗物实体（持久化于 CivilizationRelicBank.json）
/// </summary>
public sealed class CivilizationRelic
{
    public string Id { get; set; } = string.Empty;
    public int OriginGeneration { get; set; }
    public string OriginDisasterTitle { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string AuthorRole { get; set; } = string.Empty;
    public RelicCarrierType CarrierType { get; set; }
    public float X { get; set; }
    public float Z { get; set; }
    public string RawMessage { get; set; } = string.Empty;
    public string RenderedMessage { get; set; } = string.Empty;
    public float Integrity { get; set; } = 1.0f;
    public float CreatedAtSimHour { get; set; }
    public int AgeGenerations { get; set; }
    public bool IsCatalogedInArchive { get; set; }
    public bool DiscoveredByCurrentGen { get; set; }
    public string DestructionNote { get; set; } = string.Empty;

    // 仅本局运行态使用的追踪字段（不污染跨世 JSON）
    [JsonIgnore] public int? EntrustedNpcId { get; set; }
    [JsonIgnore] public bool EntrustedCarrierDropped { get; set; }
    [JsonIgnore] public bool CreatedInCurrentRun { get; set; }
    [JsonIgnore] public HazardExposureProfile Exposure { get; } = new();

    public bool IsReadable => Integrity >= 0.20f && !string.IsNullOrWhiteSpace(RenderedMessage);
    public bool IsIntact => Integrity >= 0.80f;

    public string GetCarrierLabel() => CarrierType switch
    {
        RelicCarrierType.ShelterCapsule => "掩体密封盒",
        RelicCarrierType.RadioBeacon => "无线电信标",
        RelicCarrierType.EntrustedNote => "托付手记",
        _ => "原址刻字"
    };

    public string GetShortStatusTag()
    {
        if (IsCatalogedInArchive) return $"已入馆·完整度{Integrity * 100f:F0}%";
        if (Integrity >= 0.80f) return $"完整可读({Integrity * 100f:F0}%)";
        if (Integrity >= 0.20f) return $"半残缺({Integrity * 100f:F0}%)";
        return $"彻底损毁({Integrity * 100f:F0}%)";
    }
}

/// <summary>
/// 单轮终局的文明火种留存结算摘要（供终局复盘面板展示）
/// </summary>
public sealed record RelicSettlementSummary(
    int GenerationNumber,
    int TotalCreatedThisRun,
    int IntactOrCatalogedCount,
    int PartialReadableCount,
    int DestroyedRemnantCount,
    bool IsCivilizationGap,
    IReadOnlyList<CivilizationRelic> SettledRelics);

internal sealed class RelicBankPersistenceModel
{
    public int CurrentGeneration { get; set; }
    public List<CivilizationRelic> Relics { get; set; } = new();
}

/// <summary>
/// 世界内跨世代物理遗物仓库（CivilizationRelicBank.json）：
/// - 彻底取代上帝视角自动归档：城市资料馆仅收录 IsCatalogedInArchive == true 的真实传世记录；
/// - 未入库的实体遗物留在地图废墟中随世代自然风化（最多保留完整度最高的 12 件），供下一世 NPC 实地考古发掘。
/// </summary>
public sealed class CivilizationRelicBank
{
    public const int MaxUncatalogedWorldRelics = 12;
    public const int MaxCatalogedArchiveRelics = 24;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _sync = new();
    private readonly List<CivilizationRelic> _relics = new();
    private int _currentGeneration;

    public string? StoragePath { get; private set; }
    public int CurrentGeneration { get { lock (_sync) return _currentGeneration; } }
    public int TotalCount { get { lock (_sync) return _relics.Count; } }
    public int CatalogedCount { get { lock (_sync) return _relics.Count(r => r.IsCatalogedInArchive && r.IsReadable); } }

    public static CivilizationRelicBank LoadOrCreate(string storagePath)
    {
        var bank = new CivilizationRelicBank { StoragePath = storagePath };
        try
        {
            if (File.Exists(storagePath))
            {
                string json = File.ReadAllText(storagePath, Encoding.UTF8);
                var data = JsonSerializer.Deserialize<RelicBankPersistenceModel>(json, JsonOptions);
                if (data != null)
                {
                    lock (bank._sync)
                    {
                        bank._currentGeneration = Math.Max(0, data.CurrentGeneration);
                        if (data.Relics != null)
                            bank._relics.AddRange(data.Relics);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 文件损坏或首次创建时安全降级为空库
        }
        return bank;
    }

    public void SaveToDisk()
    {
        if (string.IsNullOrWhiteSpace(StoragePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(StoragePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string json;
            lock (_sync)
            {
                json = JsonSerializer.Serialize(new RelicBankPersistenceModel
                {
                    CurrentGeneration = _currentGeneration,
                    Relics = _relics
                }, JsonOptions);
            }
            File.WriteAllText(StoragePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (IOException)
        {
            // 磁盘临时占用时静默跳过
        }
    }

    public IReadOnlyList<CivilizationRelic> GetAllRelicsSnapshot()
    {
        lock (_sync) return _relics.ToList();
    }

    /// <summary>
    /// 供新世代开局实体化在地图废墟中的未入库物理遗物（按完整度降序，最多 12 件，并重置本轮发掘状态）
    /// </summary>
    public List<CivilizationRelic> PrepareWorldRelicsForNewGeneration()
    {
        lock (_sync)
        {
            var worldRelics = _relics
                .Where(r => !r.IsCatalogedInArchive)
                .OrderByDescending(r => r.Integrity)
                .ThenByDescending(r => r.OriginGeneration)
                .Take(MaxUncatalogedWorldRelics)
                .ToList();

            foreach (var r in worldRelics)
            {
                r.DiscoveredByCurrentGen = false;
                r.CreatedInCurrentRun = false;
            }
            return worldRelics;
        }
    }

    /// <summary>
    /// 供世界内 AI 浏览的城市资料馆目录：严格只返回 IsCatalogedInArchive == true 且可读的真实传世记录！
    /// 若前代全灭且无人留存/入库，返回空数组（真实文明断代）。
    /// </summary>
    public IReadOnlyList<ArchiveIndexEntry> BuildCatalogIndexForAi(int maxEntries = 6)
    {
        lock (_sync)
        {
            var cataloged = _relics
                .Where(r => r.IsCatalogedInArchive && r.IsReadable)
                .OrderByDescending(r => r.OriginGeneration)
                .ThenByDescending(r => r.Integrity)
                .Take(maxEntries)
                .ToList();

            var list = new List<ArchiveIndexEntry>(cataloged.Count);
            for (int i = 0; i < cataloged.Count; i++)
            {
                var r = cataloged[i];
                list.Add(new ArchiveIndexEntry(
                    Code: r.Id,
                    Disaster: r.OriginDisasterTitle,
                    SurvivalPercent: (int)MathF.Round(r.Integrity * 100f),
                    Tags: $"{r.GetCarrierLabel()}·第{r.OriginGeneration}世·{r.AuthorRole}{r.AuthorName}"));
            }
            return list;
        }
    }

    /// <summary>
    /// 供 NPC 在城市资料馆实际借阅一卷已入库遗物记录（绝对不读上帝视角战报！）
    /// </summary>
    public bool TryBorrowCatalogedRelic(
        string? requestedId,
        out string relicId,
        out string title,
        out string brief)
    {
        lock (_sync)
        {
            var cataloged = _relics
                .Where(r => r.IsCatalogedInArchive && r.IsReadable)
                .OrderByDescending(r => r.OriginGeneration)
                .ThenByDescending(r => r.Integrity)
                .ToList();

            if (cataloged.Count == 0)
            {
                relicId = string.Empty;
                title = string.Empty;
                brief = string.Empty;
                return false;
            }

            CivilizationRelic? target = null;
            if (!string.IsNullOrWhiteSpace(requestedId))
            {
                string req = requestedId.Trim();
                target = cataloged.FirstOrDefault(r => string.Equals(r.Id, req, StringComparison.OrdinalIgnoreCase));
            }
            target ??= cataloged[0];

            relicId = target.Id;
            title = $"第{target.OriginGeneration}世·{target.OriginDisasterTitle}({target.GetCarrierLabel()})";
            brief = $"[第{target.OriginGeneration}世 {target.AuthorRole}{target.AuthorName} 留痕·完整度{target.Integrity * 100f:F0}%] {target.RenderedMessage}";
            return true;
        }
    }

    /// <summary>
    /// 新世代 NPC 将实地考古发掘到的可读遗物亲手送入城市资料馆归档入库
    /// </summary>
    public bool TryCatalogDiscoveredRelic(string relicId)
    {
        if (string.IsNullOrWhiteSpace(relicId)) return false;
        lock (_sync)
        {
            var r = _relics.FirstOrDefault(x => string.Equals(x.Id, relicId, StringComparison.OrdinalIgnoreCase));
            if (r == null || !r.IsReadable || r.IsCatalogedInArchive) return false;
            r.IsCatalogedInArchive = true;
            SaveToDisk();
            return true;
        }
    }

    /// <summary>
    /// 四类载体真实物理抗毁公式：返回灾难结束后该遗物的完整度（0.0 ~ 1.0）
    /// </summary>
    public static float ComputePostDisasterIntegrity(RelicCarrierType carrier, HazardExposureProfile exposure, bool entrustedSurvived = false)
    {
        if (carrier == RelicCarrierType.EntrustedNote && entrustedSurvived)
            return 1.0f;

        float heat = Math.Clamp(exposure.PeakHeat, 0f, 1.5f);
        float tox = Math.Clamp(exposure.PeakToxicity, 0f, 1.5f);
        float emp = Math.Clamp(exposure.PeakEmp, 0f, 1.5f);
        float kin = Math.Clamp(exposure.PeakKinetic, 0f, 1.5f);

        float damage = carrier switch
        {
            // 掩体密封盒：极抗火/毒/EMP，但承受高强度塌陷/地裂/熔岩动能时直接掩埋摧毁
            RelicCarrierType.ShelterCapsule =>
                heat * 0.08f + tox * 0.05f + emp * 0.04f + kin * 0.96f,

            // 循环无线电信标：极易被 EMP / 强雷暴 / 动能轨道打击烧毁
            RelicCarrierType.RadioBeacon =>
                heat * 0.45f + tox * 0.20f + emp * 0.98f + kin * 0.78f,

            // 托付手记（受托人半路遇难降级掉落）：纸质/随身笔记，极易被大火、毒蚀与冲击损毁
            RelicCarrierType.EntrustedNote =>
                heat * 0.82f + tox * 0.68f + emp * 0.12f + kin * 0.75f,

            // 原址刻字 / 随身遗物：零门槛但最易损
            _ =>
                heat * 0.88f + tox * 0.75f + emp * 0.10f + kin * 0.85f
        };

        return Math.Clamp(1.0f - damage, 0.0f, 1.0f);
    }

    /// <summary>
    /// 确定性物理残缺熵增：
    /// - Integrity >= 0.80：原文完整可读；
    /// - 0.20 <= Integrity < 0.80：按固定种子与损毁比例将片段替换为对应灾种痕迹（保留部分碎片供下世 AI 破译）；
    /// - Integrity < 0.20：彻底不可读，返回空串并生成残骸描述。
    /// </summary>
    public static (string RenderedMessage, string DestructionNote) RenderDegradedMessage(
        string rawMessage,
        RelicCarrierType carrier,
        float integrity,
        HazardExposureProfile exposure,
        int deterministicSeed)
    {
        string cleanRaw = (rawMessage ?? string.Empty).Trim();
        if (integrity >= 0.80f)
            return (cleanRaw, string.Empty);

        if (integrity < 0.20f)
        {
            string note = BuildDestroyedRemnantDescription(carrier, exposure);
            return (string.Empty, note);
        }

        if (cleanRaw.Length <= 6)
            return (cleanRaw, string.Empty);

        // 损毁比例映射到需要被抹除的字符块占比（0.20 -> 抹除约 58%；0.79 -> 抹除约 14%）
        float damageRatio = Math.Clamp((0.80f - integrity) / 0.60f, 0.05f, 1.0f);
        int chunksToMask = damageRatio >= 0.65f ? 3 : (damageRatio >= 0.30f ? 2 : 1);
        string traceTag = exposure.GetDominantTraceTag();

        var rng = new Random(deterministicSeed ^ cleanRaw.Length * 31);
        int len = cleanRaw.Length;
        int spanLen = Math.Clamp((int)MathF.Round(len * (0.14f + damageRatio * 0.16f)), 2, Math.Max(2, len / 3));

        // 选取不重叠的 1~3 个区段替换为灾种残缺标记，保证首尾仍留有可辨识线索/人名/情感残句
        var intervals = new List<(int Start, int End)>(chunksToMask);
        for (int c = 0; c < chunksToMask; c++)
        {
            int zoneStart = Math.Clamp((int)(len * (0.12f + c * 0.28f)), 1, Math.Max(1, len - spanLen - 1));
            int zoneMax = Math.Clamp(zoneStart + Math.Max(2, len / 5), zoneStart + 1, Math.Max(zoneStart + 1, len - spanLen));
            int start = rng.Next(zoneStart, zoneMax);
            int end = Math.Min(len, start + spanLen);
            if (intervals.Count == 0 || start > intervals[^1].End + 1)
                intervals.Add((start, end));
        }

        intervals.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var sb = new StringBuilder(len + intervals.Count * traceTag.Length);
        int cursor = 0;
        for (int i = 0; i < intervals.Count; i++)
        {
            var (st, ed) = intervals[i];
            if (st > cursor) sb.Append(cleanRaw.AsSpan(cursor, st - cursor));
            sb.Append(traceTag);
            cursor = Math.Max(cursor, ed);
        }
        if (cursor < len) sb.Append(cleanRaw.AsSpan(cursor));

        return (sb.ToString(), string.Empty);
    }

    public static string BuildDestroyedRemnantDescription(RelicCarrierType carrier, HazardExposureProfile exposure)
    {
        float max = MathF.Max(MathF.Max(exposure.PeakHeat, exposure.PeakToxicity), MathF.Max(exposure.PeakEmp, exposure.PeakKinetic));
        return carrier switch
        {
            RelicCarrierType.ShelterCapsule => exposure.PeakKinetic >= max * 0.7f
                ? "一只被塌陷巨石彻底压扁撕裂的密封金属盒，内部记录已化为碎末"
                : "一只融化变形的深层密封金属盒，字迹已彻底烧毁",
            RelicCarrierType.RadioBeacon => exposure.PeakEmp >= max * 0.7f
                ? "一台被强电磁脉冲彻底击穿烧焦的无线电信标，存储芯片已熔断"
                : "一台残破的循环电台残骸，只剩无意义的静电杂音",
            RelicCarrierType.EntrustedNote => "一册浸满灰烬与污渍的残破手记，纸页碳化碎裂无法辨认",
            _ => exposure.PeakHeat >= max * 0.7f
                ? "一片焦黑剥落的墙面刻痕，曾经留下的字迹已被烈焰抹平"
                : "几处被腐蚀风化磨平的模糊刻痕，证明曾有人挣扎过却已读不出真相"
        };
    }

    /// <summary>
    /// 跨世代自然风化衰减：已入库至资料馆的档案不再风化；留在废墟中的物理遗物随世代缓慢老化并重新渲染残缺文本
    /// </summary>
    public void AdvanceGenerationWeathering()
    {
        lock (_sync)
        {
            for (int i = 0; i < _relics.Count; i++)
            {
                var r = _relics[i];
                if (r.CreatedInCurrentRun) continue;
                r.AgeGenerations++;
                if (r.IsCatalogedInArchive) continue;

                float decay = r.CarrierType switch
                {
                    RelicCarrierType.ShelterCapsule => 0.04f,
                    RelicCarrierType.RadioBeacon => 0.09f,
                    RelicCarrierType.EntrustedNote => 0.12f,
                    _ => 0.16f
                };
                r.Integrity = MathF.Max(0f, r.Integrity - decay);
                var (rendered, note) = RenderDegradedMessage(
                    r.RawMessage,
                    r.CarrierType,
                    r.Integrity,
                    r.Exposure,
                    r.Id.GetHashCode(StringComparison.Ordinal) ^ r.AgeGenerations);
                r.RenderedMessage = rendered;
                if (!string.IsNullOrWhiteSpace(note)) r.DestructionNote = note;
            }
        }
    }

    /// <summary>
    /// 终局统一结算本世代所有物理留痕与前代风化，持久化至 CivilizationRelicBank.json
    /// </summary>
    public RelicSettlementSummary SettleCompletedRun(
        int generationNumber,
        string disasterTitle,
        IReadOnlyList<NPCAgent> agents,
        IReadOnlyList<CivilizationRelic> createdThisRun,
        int seed)
    {
        lock (_sync)
        {
            _currentGeneration = Math.Max(_currentGeneration + 1, generationNumber);

            // 1. 先让前世遗留在废墟中的旧遗物经历一次跨代自然风化
            AdvanceGenerationWeathering();

            int intactOrCataloged = 0;
            int partialReadable = 0;
            int destroyed = 0;
            var settledThisRun = new List<CivilizationRelic>(createdThisRun.Count);

            // 2. 结算本轮新创建的全部物理留痕
            for (int i = 0; i < createdThisRun.Count; i++)
            {
                var r = createdThisRun[i];
                r.OriginGeneration = _currentGeneration;
                if (string.IsNullOrWhiteSpace(r.OriginDisasterTitle))
                    r.OriginDisasterTitle = disasterTitle;

                bool entrustedSurvived = false;
                if (r.CarrierType == RelicCarrierType.EntrustedNote && r.EntrustedNpcId is int eid && eid >= 0 && eid < agents.Count)
                {
                    var trustee = agents[eid];
                    if (trustee.IsAlive || trustee.HasEscapedRegion)
                    {
                        entrustedSurvived = true;
                        r.IsCatalogedInArchive = true;
                        r.X = trustee.X;
                        r.Z = trustee.Z;
                    }
                    else
                    {
                        r.EntrustedCarrierDropped = true;
                        r.X = trustee.X;
                        r.Z = trustee.Z;
                    }
                }
                else
                {
                    // 若作者本人活到终局或成功逃离边界，其亲手封存的可读记录在终局后由幸存者带入资料馆归档
                    var author = agents.FirstOrDefault(a => a.Name == r.AuthorName && a.Occupation == r.AuthorRole);
                    if (author != null && (author.IsAlive || author.HasEscapedRegion))
                    {
                        r.IsCatalogedInArchive = true;
                    }
                }

                r.Integrity = ComputePostDisasterIntegrity(r.CarrierType, r.Exposure, entrustedSurvived);
                var (rendered, note) = RenderDegradedMessage(
                    r.RawMessage,
                    r.CarrierType,
                    r.Integrity,
                    r.Exposure,
                    seed ^ (i + 1) * 7919);

                r.RenderedMessage = rendered;
                r.DestructionNote = note;
                if (!r.IsReadable)
                    r.IsCatalogedInArchive = false;

                r.CreatedInCurrentRun = false;

                if (r.IsCatalogedInArchive || r.IsIntact) intactOrCataloged++;
                else if (r.IsReadable) partialReadable++;
                else destroyed++;

                _relics.Add(r);
                settledThisRun.Add(r);
            }

            // 3. 裁剪上限：入库记录保留最新 24 条，地图废墟未入库遗物保留完整度最高的最多 12 件
            var cataloged = _relics
                .Where(r => r.IsCatalogedInArchive && r.IsReadable)
                .OrderByDescending(r => r.OriginGeneration)
                .ThenByDescending(r => r.Integrity)
                .Take(MaxCatalogedArchiveRelics)
                .ToList();

            var uncataloged = _relics
                .Where(r => !r.IsCatalogedInArchive)
                .OrderByDescending(r => r.Integrity)
                .ThenByDescending(r => r.OriginGeneration)
                .Take(MaxUncatalogedWorldRelics)
                .ToList();

            _relics.Clear();
            _relics.AddRange(cataloged);
            _relics.AddRange(uncataloged);

            SaveToDisk();

            int aliveCount = agents.Count(a => a.IsAlive || a.HasEscapedRegion);
            bool isGap = aliveCount == 0 && (intactOrCataloged + partialReadable) == 0;

            return new RelicSettlementSummary(
                GenerationNumber: _currentGeneration,
                TotalCreatedThisRun: settledThisRun.Count,
                IntactOrCatalogedCount: intactOrCataloged,
                PartialReadableCount: partialReadable,
                DestroyedRemnantCount: destroyed,
                IsCivilizationGap: isGap,
                SettledRelics: settledThisRun);
        }
    }
}
