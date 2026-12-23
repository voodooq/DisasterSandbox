using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class EndgameAndDiplomacyTests
{
    [Fact]
    public void Disasters_RandomizeOriginAcrossSeeds_AndStayDeterministicForSameSeed()
    {
        // 不同种子下，火灾引爆后的风向与燃烧格分布应明显不同，证明不再是固定脚本套路
        var eA1 = new SimulationEngine(WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 1001), new FireDisasterModule());
        var eA2 = new SimulationEngine(WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 1001), new FireDisasterModule());
        var eB = new SimulationEngine(WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 8899), new FireDisasterModule());

        // 快速推进跨越倒计时引爆点
        for (int i = 0; i < 40; i++)
        {
            eA1.Step(dtSec: 1.0f, simHoursPerSec: 0.7f);
            eA2.Step(dtSec: 1.0f, simHoursPerSec: 0.7f);
            eB.Step(dtSec: 1.0f, simHoursPerSec: 0.7f);
        }

        // 同种子火势网格完全逐格一致（确定性可复现）
        for (int c = 0; c < eA1.Grid.FireIntensity.Length; c++)
            Assert.Equal(eA1.Grid.FireIntensity[c], eA2.Grid.FireIntensity[c], precision: 4);

        // 不同种子火势起爆与蔓延格分布显著不同（告别固定路线）
        int fireDiffCells = 0;
        for (int c = 0; c < eA1.Grid.FireIntensity.Length; c++)
            if (MathF.Abs(eA1.Grid.FireIntensity[c] - eB.Grid.FireIntensity[c]) > 0.15f)
                fireDiffCells++;

        Assert.True(fireDiffCells > 0, "不同种子下的灾难起爆火场分布应体现随机差异");
    }

    [Fact]
    public void KolSystem_AudienceFitDifferentiatesByTraitsAndRole()
    {
        var doctor = new NPCAgent
        {
            Role = AgentRole.Doctor,
            DisasterConfidence = 0.85f,
            Traits = new AgentTraits { Altruism = 0.85f, RiskAversion = 0.80f, AuthorityTrust = 0.75f, Skepticism = 0.15f }
        };
        var skeptic = new NPCAgent
        {
            Role = AgentRole.Civilian,
            DisasterConfidence = 0.15f,
            Traits = new AgentTraits { Skepticism = 0.90f, AuthorityTrust = 0.15f, Conformity = 0.25f, Altruism = 0.40f }
        };
        var looterType = new NPCAgent
        {
            Role = AgentRole.Civilian,
            DisasterConfidence = 0.70f,
            SuppliesDays = 1.0f,
            Panic = 0.75f,
            Traits = new AgentTraits { Altruism = 0.12f, RiskAversion = 0.20f, Skepticism = 0.50f }
        };

        // 医生适合秩序撤离派，对末日掠夺派与辟谣派完全免疫
        Assert.True(KolSystem.EvaluateAudienceFit(doctor, KolIdeology.OrderlyEvacuation) > 0.5f);
        Assert.True(KolSystem.EvaluateAudienceFit(doctor, KolIdeology.AnarchistLooter) < 0f);
        Assert.True(KolSystem.EvaluateAudienceFit(doctor, KolIdeology.Denialist) < 0f);

        // 极端怀疑论者适合否认辟谣派，抗拒秩序撤离派
        Assert.True(KolSystem.EvaluateAudienceFit(skeptic, KolIdeology.Denialist) > 0.5f);
        Assert.True(KolSystem.EvaluateAudienceFit(skeptic, KolIdeology.OrderlyEvacuation) < 0f);

        // 极度利己缺粮者容易被末日掠夺派拉拢
        Assert.True(KolSystem.EvaluateAudienceFit(looterType, KolIdeology.AnarchistLooter) > 0.5f);
    }

    [Fact]
    public void KolSystem_OverRecruitingDepletesSuppliesAndCausesDefectionOrStarvation()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 3030);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var kol = engine.Agents[0];
        kol.FactionSupplies = 0.2f; // 势力公粮已近乎见底

        // 安排 30 名已濒临断粮的追随者依附该 KOL，并锁定为非囤货动作
        for (int i = 10; i < 40; i++)
        {
            var f = engine.Agents[i];
            f.IsKol = false;
            f.FollowingKolId = kol.Id;
            f.Allegiance = 0.20f;
            f.SuppliesDays = 0.15f;
            f.CurrentAction = ActionType.LiveNormally;
            f.ActionLockTimer = 999f;
        }

        // 推进 95 秒（加速消耗），观察断粮叛逃与最终饿死
        for (int s = 0; s < 95; s++)
            engine.Step(dtSec: 1.0f, simHoursPerSec: 0.25f);

        int starvedDeaths = engine.Agents.Count(a => !a.IsAlive && a.CauseOfDeath == DeathCause.Starvation);

        Assert.True(engine.Kols.TotalStarvationDefections > 0,
            $"势力断粮应引发追随者叛逃，实际叛逃数: {engine.Kols.TotalStarvationDefections}");
        Assert.True(starvedDeaths > 0,
            $"彻底断粮且无补给的市民应出现饿死记录，实际饿死数: {starvedDeaths}");
    }

    [Fact]
    public void KolSystem_FormsAlliancesAndExecutesSabotages()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 4821);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 确保存在多个不同阵营 KOL（秩序撤离 + 囤货固守可结盟，否认/掠夺互相陷害）
        engine.AppointPlayerKol(5, KolIdeology.AnarchistLooter, "抢光物资才能活！");
        engine.AppointPlayerKol(8, KolIdeology.FortifyAndHoard, "囤够干粮死守社区！");

        // 推进足够多轮外交周期（每 13s 一次，推进 260s = 20 轮外交博弈）
        for (int s = 0; s < 260; s++)
            engine.Step(dtSec: 1.0f, simHoursPerSec: 0.04f);

        Assert.True(engine.Kols.TotalAlliancesFormed > 0,
            $"相容派系 KOL 应至少缔结 1 次同盟，实际: {engine.Kols.TotalAlliancesFormed}");
        Assert.True(engine.Kols.TotalSabotagesExecuted > 0,
            $"对立阵营 KOL 应至少发动 1 次互相陷害，实际: {engine.Kols.TotalSabotagesExecuted}");
    }

    [Fact]
    public void Endgame_AllDeadTriggersDisasterVictoryImmediately()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 5150);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 模拟极端灭绝场景：所有市民生命值归零（倒计时远未结束）
        foreach (var a in engine.Agents)
        {
            a.Health = 0f;
            a.CurrentAction = ActionType.Dead;
            a.CauseOfDeath = DeathCause.AlienStrike;
        }

        engine.Step(dtSec: 0.5f);

        Assert.True(engine.IsCompleted);
        Assert.Equal(SimulationEndState.DisasterVictory, engine.EndState);
        Assert.Equal(0, engine.AliveCount);

        var report = engine.GenerateReport();
        Assert.Equal(SimulationEndState.DisasterVictory, report.EndState);
        Assert.Equal(0, report.Survivors);
        Assert.Empty(report.SurvivorProfiles);
        Assert.NotEmpty(report.FinalCasualties);
        Assert.Contains("灾难一方获胜", report.FormatConsoleSummary());
    }

    [Fact]
    public void Endgame_TimeUpWithAliveAgentsTriggersSurvivorsVictoryAndListsSurvivors()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 6060);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 给一批位于北山安全区的市民充足口粮，确保时间走完时存在明确幸存者
        for (int i = 0; i < 15; i++)
        {
            var s = engine.Agents[i];
            s.X = 0f;
            s.Z = engine.Layout.SafeZoneZ - 12f;
            s.SuppliesDays = 25f;
            s.Health = 1.0f;
        }

        int guard = 0;
        while (!engine.IsCompleted && guard++ < 500)
            engine.Step(dtSec: 1.0f, simHoursPerSec: 0.4f);

        Assert.True(engine.IsCompleted);
        Assert.Equal(SimulationEndState.SurvivorsVictory, engine.EndState);
        Assert.True(engine.AliveCount > 0);

        var report = engine.GenerateReport();
        Assert.Equal(SimulationEndState.SurvivorsVictory, report.EndState);
        Assert.Equal(engine.AliveCount, report.Survivors);
        Assert.Equal(report.Survivors, report.SurvivorProfiles.Count);
        Assert.NotEmpty(report.TopFactions);
        Assert.Contains("人类文明幸存", report.FormatConsoleSummary());
    }

    [Fact]
    public void NpcIdentity_GeneratesUniqueChineseNamesAndRichOccupations()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 4821);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var uniqueNames = new HashSet<string>();
        var uniqueOccupations = new HashSet<string>();
        foreach (var a in engine.Agents)
        {
            Assert.False(string.IsNullOrWhiteSpace(a.Name));
            Assert.DoesNotContain("NPC-", a.Name);
            Assert.False(string.IsNullOrWhiteSpace(a.Occupation));
            uniqueNames.Add(a.Name);
            uniqueOccupations.Add(a.Occupation);
        }

        // 1,000 人全部拥有唯一中文姓名且涵盖至少 20 种真实社会职业
        Assert.Equal(engine.Agents.Count, uniqueNames.Count);
        Assert.True(uniqueOccupations.Count >= 20, $"应涵盖至少 20 种细分职业，实际 {uniqueOccupations.Count}");
    }

    [Fact]
    public void Vehicle_ConsumesFuelAndForcesPassengersToWalkWhenEmpty()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 4242);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var v = engine.Vehicles[0];
        v.IsAbandoned = false;
        v.IsDestroyed = false;
        v.Fuel = 0.6f; // 极少余油，几秒内必然耗尽
        var p = engine.Agents[5];
        p.VehicleId = v.Id;
        v.PassengerIds.Add(p.Id);

        for (int i = 0; i < 16; i++)
            engine.Step(dtSec: 0.5f);

        Assert.True(v.OutOfFuel, "载具行驶耗尽汽油后应标记 OutOfFuel");
        Assert.True(v.IsAbandoned, "没油抛锚后载具应停止行动");
        Assert.Equal(0f, v.Fuel, precision: 3);
        Assert.Null(p.VehicleId);
        Assert.Empty(v.PassengerIds);
    }

    [Fact]
    public void Vehicle_RamsAndKnocksBackZombiesAtHighSpeed()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 4343);
        var engine = new SimulationEngine(cfg, new ZombieDisasterModule());

        var v = engine.Vehicles[0];
        v.IsAbandoned = false;
        v.IsDestroyed = false;
        v.Fuel = v.MaxFuel;

        // 将一名僵尸放到行驶车辆正前方 2m 处
        var z = engine.Agents[10];
        z.IsZombie = true;
        z.X = v.X + v.HeadingX * 1.8f;
        z.Z = v.Z + v.HeadingZ * 1.8f;

        for (int i = 0; i < 4; i++)
            engine.Step(dtSec: 0.25f);

        Assert.True(v.ZombiesRammed >= 1, $"高速车辆应撞开前方拦路僵尸，实际撞击数: {v.ZombiesRammed}");
    }

    [Fact]
    public void Pedestrian_LeavesRoadToFleeImmediateDanger()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 4444);
        var engine = new SimulationEngine(cfg, new ZombieDisasterModule());

        var npc = engine.Agents[12];
        npc.VehicleId = null;
        npc.InSafeZone = false;
        int origEdge = npc.WalkEdgeId;

        // 在行人身旁 5m 处放一只近身僵尸，验证行人立刻脱离原道路灵活逃跑
        var z = engine.Agents[20];
        z.IsZombie = true;
        z.X = npc.X + 4.5f;
        z.Z = npc.Z;

        engine.Step(dtSec: 0.25f);

        Assert.True(origEdge >= 0);
        Assert.Equal(-1, npc.WalkEdgeId);
    }
}
