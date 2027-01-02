using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Narrative;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// v1.6.1-p1 POV 主角登机 4s 后自动让镜、机坪关键节点短暂回切、以及 12s 通用防静止切镜兜底专项单测。
/// </summary>
public sealed class PovBoardedAutoDirectorTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    private static SimulationEngine CreatePovEngine(int pop = 10, int seed = 7101)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(pop, seed: seed, maxKols: 2, saboteurMode: SaboteurMode.Off);
        cfg.PovArchetype = ProtagonistArchetype.ShrewdHoarder;
        return new SimulationEngine(cfg, new FireDisasterModule());
    }

    [Fact]
    public void PovBoarded_Holds4SecondsThenYieldsToActiveCityCitizen()
    {
        var engine = CreatePovEngine();
        Assert.True(engine.Torch.IsActive);
        int povId = engine.Torch.CurrentBearerNpcId;
        var pov = engine.Agents[povId];

        // 安排一名城内未登机活跃市民（正在施工/奔跑）
        int cityId = (povId + 1) % engine.Agents.Count;
        var cityNpc = engine.Agents[cityId];
        cityNpc.VisualPose = NpcVisualPose.Working;
        cityNpc.TaskWorkAnimTimerSec = 20f;
        cityNpc.ActiveTaskKind = NpcTaskKind.Repair;
        cityNpc.X = 12f;
        cityNpc.Z = 18f;

        // 模拟 POV 主角登上直升机待飞
        pov.IsBoardedEvacAircraft = true;
        pov.X = engine.Helipad.X;
        pov.Z = engine.Helipad.Z;
        engine.Helipad.BoardedNpcIds.Add(pov.Id);
        engine.Helipad.State = EvacAircraftState.ReadyBoarding;

        var director = new AutoDirector { PovFollowMode = true };

        // 首帧进入 4.0s 登机特写
        Assert.True(director.Tick(engine, 0.5f, -1, out var boardShot));
        Assert.NotNull(boardShot);
        Assert.Equal(DirectorShotKind.HelipadFocus, boardShot!.Kind);
        Assert.Equal("主角登机待飞", boardShot.ReasonLabel);
        Assert.True(director.IsPovBoardedHoldActive);
        Assert.False(director.IsPovBoardedYielded);

        // 3.0s 内仍保持登机特写，不提前切走
        Assert.False(director.Tick(engine, 2.5f, -1, out _));
        Assert.False(director.IsPovBoardedYielded);

        // 满 4.0s 后自动解除锁定、发出一次性顶部提示、并切到城内未登机活跃市民
        Assert.True(director.Tick(engine, 1.6f, -1, out var yieldShot));
        Assert.True(director.IsPovBoardedYielded);
        Assert.True(director.ConsumePovBoardedYieldNotice());
        Assert.False(director.ConsumePovBoardedYieldNotice());
        Assert.NotNull(yieldShot);
        Assert.Equal(DirectorShotKind.NpcCloseup, yieldShot!.Kind);
        Assert.NotEqual(povId, yieldShot.TargetNpcId);
        Assert.False(engine.Agents[yieldShot.TargetNpcId].IsBoardedEvacAircraft);
    }

    [Fact]
    public void PovBoarded_BriefCutawayOnBoardingIncrease_AndAmbientNeverPreemptsP0OrP1()
    {
        var engine = CreatePovEngine();
        int povId = engine.Torch.CurrentBearerNpcId;
        var pov = engine.Agents[povId];
        int cityId = (povId + 1) % engine.Agents.Count;
        engine.Agents[cityId].VisualPose = NpcVisualPose.Working;
        engine.Agents[cityId].TaskWorkAnimTimerSec = 30f;

        pov.IsBoardedEvacAircraft = true;
        engine.Helipad.BoardedNpcIds.Add(povId);
        engine.Helipad.State = EvacAircraftState.ReadyBoarding;

        var director = new AutoDirector { PovFollowMode = true };
        director.Tick(engine, 0.5f, -1, out _);
        director.Tick(engine, 4.1f, -1, out _); // 进入已让镜状态
        Assert.True(director.IsPovBoardedYielded);

        // 1. 机坪登机人数增加 (1 -> 2)：触发 4s 短暂回切，结束后切回城内
        int otherBoardedId = (povId + 2) % engine.Agents.Count;
        engine.Agents[otherBoardedId].IsBoardedEvacAircraft = true;
        engine.Helipad.BoardedNpcIds.Add(otherBoardedId);

        Assert.True(director.Tick(engine, 0.5f, -1, out var cutaway));
        Assert.NotNull(cutaway);
        Assert.Equal(DirectorShotKind.HelipadFocus, cutaway!.Kind);
        Assert.Equal("机坪登机进度", cutaway.ReasonLabel);

        // 4s 后自动切回城内未登机居民
        Assert.True(director.Tick(engine, 4.1f, -1, out var backShot));
        Assert.NotNull(backShot);
        Assert.Equal(DirectorShotKind.NpcCloseup, backShot!.Kind);
        Assert.False(engine.Agents[backShot.TargetNpcId].IsBoardedEvacAircraft);

        // 2. 低优先级 40s 巡检回切不得抢占城内 P1_Highlight / P0_Emergency 镜头
        director.FocusScheduler.Submit(new DirectorFocusRequest(
            DirectorFocusPriority.P1_Highlight, "crisis_p1", cityId, 10f, 10f, 60f, "城内关键高光"), out _);
        bool preempted = director.Tick(engine, 45.0f, -1, out var maybeShot);
        if (preempted && maybeShot != null)
            Assert.NotEqual("机坪巡检回切", maybeShot.ReasonLabel);
    }

    [Fact]
    public void AntiStallGuard_SwitchesAwayAfter12SecondsOnStationaryIdleTarget()
    {
        var engine = CreatePovEngine(pop: 6, seed: 7109);
        int povId = engine.Torch.CurrentBearerNpcId;
        var pov = engine.Agents[povId];
        // 让 POV 主角完全静止无动作无发言
        pov.VisualPose = NpcVisualPose.Normal;
        pov.TaskWorkAnimTimerSec = 0f;
        pov.CelebrationAnimTimerSec = 0f;
        pov.X = 5f;
        pov.Z = 5f;

        // 另一位市民正在城内移动工作
        int activeId = (povId + 1) % engine.Agents.Count;
        var active = engine.Agents[activeId];
        active.VisualPose = NpcVisualPose.Working;
        active.TaskWorkAnimTimerSec = 60f;
        active.X = 40f;
        active.Z = 40f;

        var director = new AutoDirector { PovFollowMode = true };
        Assert.True(director.Tick(engine, 0.5f, -1, out var initial));
        Assert.Equal(povId, initial!.TargetNpcId);

        // 静止累计 10s：尚未触发防静止切镜
        for (int i = 0; i < 10; i++)
            director.Tick(engine, 1.0f, -1, out _);
        Assert.Equal(povId, director.CurrentShot!.TargetNpcId);

        // 累计超过 12s（13.0s）：自动切离静止目标并放入 20s 冷却
        bool switched = false;
        DirectorShotCommand? switchedShot = null;
        for (int i = 0; i < 5; i++)
        {
            if (director.Tick(engine, 1.0f, -1, out var s) && s != null && s.TargetNpcId != povId)
            {
                switched = true;
                switchedShot = s;
                break;
            }
        }
        Assert.True(switched);
        Assert.NotNull(switchedShot);
        Assert.Equal(povId, director.LastStallCoordinatedNpcId);
        Assert.NotEqual(povId, switchedShot!.TargetNpcId);
    }

    [Fact]
    public void Reset_ClearsAllBoardingYieldAndAntiStallState()
    {
        var engine = CreatePovEngine();
        int povId = engine.Torch.CurrentBearerNpcId;
        var pov = engine.Agents[povId];
        pov.IsBoardedEvacAircraft = true;
        engine.Helipad.BoardedNpcIds.Add(povId);
        engine.Helipad.State = EvacAircraftState.ReadyBoarding;

        var director = new AutoDirector { PovFollowMode = true };
        director.Tick(engine, 0.5f, -1, out _);
        director.Tick(engine, 4.1f, -1, out _);
        Assert.True(director.IsPovBoardedYielded);

        director.Reset();
        Assert.False(director.IsPovBoardedYielded);
        Assert.False(director.IsPovBoardedHoldActive);
        Assert.False(director.ConsumePovBoardedYieldNotice());
        Assert.Equal(-1, director.LastStallCoordinatedNpcId);
        Assert.Null(director.CurrentShot);

        // 重置后新局可再次正常进入 4s 登机特写
        Assert.True(director.Tick(engine, 0.5f, -1, out var reBoard));
        Assert.Equal("主角登机待飞", reBoard!.ReasonLabel);
        Assert.True(director.IsPovBoardedHoldActive);
    }

    [Fact]
    public void CoreRedlines_PromptSha256AndCsv41Columns_RemainLocked()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        Assert.Equal(LockedStaticPromptSha256, Convert.ToHexString(SHA256.HashData(utf8)));
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
