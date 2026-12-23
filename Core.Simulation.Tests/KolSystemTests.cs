using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class KolSystemTests
{
    [Fact]
    public void KolSystem_AutomaticallyEmergesKolsAndConvertsFollowers()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 4821);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 推进 80 秒模拟，验证草根 KOL 自动涌现并转化周边市民
        for (int i = 0; i < 80; i++)
            engine.Step(dtSec: 1.0f);

        int kolCount = engine.Agents.Count(a => a.IsAlive && a.IsKol);
        int followerCount = engine.Agents.Count(a => a.IsAlive && a.FollowingKolId != null);

        Assert.True(kolCount >= 3, $"应自动涌现至少 3 名 KOL，实际 {kolCount}");
        Assert.True(followerCount >= 30, $"KOL 应成功转化至少 30 名追随者，实际 {followerCount}");
    }

    [Fact]
    public void KolSystem_PlayerAppointedKolEnforcesIdeologyExecution()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 777);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var kol = engine.Agents[5];
        Assert.True(engine.AppointPlayerKol(kol.Id, KolIdeology.OrderlyEvacuation, "全员听令立刻向北山撤离！"));
        Assert.True(kol.IsKol);
        Assert.True(kol.IsPlayerAppointedKol);

        // 把 12 名普通高从众市民放到玩家册封的 KOL 身边 15m 内
        var nearbyIds = new List<int>();
        for (int i = 20; i < 32; i++)
        {
            var c = engine.Agents[i];
            c.IsKol = false;
            c.FollowingKolId = null;
            c.X = kol.X + (i - 25) * 1.5f;
            c.Z = kol.Z + 4f;
            c.Traits.Conformity = 0.85f;
            c.Traits.Skepticism = 0.15f;
            c.DisasterConfidence = 0.10f;
            c.ActionLockTimer = 0f;
            nearbyIds.Add(c.Id);
        }

        // 推进 12 秒，让 KOL 完成布道转化且追随者切入 Utility AI 执行
        for (int s = 0; s < 24; s++)
            engine.Step(dtSec: 0.5f);

        int converted = nearbyIds.Count(id => engine.Agents[id].FollowingKolId == kol.Id);
        int executingEvac = nearbyIds.Count(id =>
            engine.Agents[id].CurrentAction is ActionType.Evacuate or ActionType.HelpOthers or ActionType.FleeDanger);

        Assert.True(converted >= 8, $"周边市民应大规模转化为追随者，实际 {converted}/12");
        Assert.True(executingEvac >= 6, $"追随者应切实按秩序撤离思想执行行动，实际 {executingEvac}/12");
    }

    [Fact]
    public void KolSystem_DeceasedKolReleasesFollowersWithPanicShock()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 888);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var kol = engine.Agents[0];
        var follower = engine.Agents[25];
        follower.FollowingKolId = kol.Id;
        follower.Allegiance = 0.9f;
        follower.Panic = 0.2f;

        // 令 KOL 遇难后推进 4 秒，验证追随关系自动解除且追随者产生恐慌冲击
        kol.Health = 0f;
        kol.CauseOfDeath = DeathCause.Fire;

        for (int s = 0; s < 8; s++)
            engine.Step(dtSec: 0.5f);

        Assert.Null(follower.FollowingKolId);
        Assert.True(follower.Panic > 0.30f);
    }

    [Fact]
    public async Task KolSystem_PlayerAppointedKolTriggersSpeechWithManifesto()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 999);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        using var scheduler = new LLMScheduler();
        scheduler.Mode = LLMRunMode.DemoMock;
        scheduler.ResetForNewSimulation(engine);

        SpeechEventArgs? captured = null;
        scheduler.OnSpeechGenerated += e =>
        {
            if (e.NpcId == 12) captured = e;
        };

        const string customIdea = "大家全部去公园集合，谁也别开车堵路！";
        Assert.True(engine.AppointPlayerKol(12, KolIdeology.FortifyAndHoard, customIdea));

        scheduler.Tick(engine, "城市特大火灾", 0.1f);
        for (int i = 0; i < 20 && captured == null; i++)
        {
            await Task.Delay(30);
            scheduler.Tick(engine, "城市特大火灾", 0.05f);
        }

        Assert.NotNull(captured);
        Assert.True(captured!.IsKol);
        Assert.True(captured.IsPlayerAppointedKol);
        Assert.Equal(KolIdeology.FortifyAndHoard, captured.Ideology);
        Assert.Equal(customIdea, captured.SpeechBubble);
    }
}
