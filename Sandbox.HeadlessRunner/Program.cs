using System.Diagnostics;
using Core.Simulation;
using Core.Simulation.Config;
using Core.Simulation.Disasters;

Console.OutputEncoding = System.Text.Encoding.UTF8;

string mode = "single";
string disastersArg = "fire,plague";
string presetArg = "medium";
int seed = 4821;
int monteCarloRuns = 100;

for (int i = 0; i < args.Length; i++)
{
    string a = args[i].ToLowerInvariant();
    if (a == "--benchmark") mode = "benchmark";
    else if (a == "--montecarlo")
    {
        mode = "montecarlo";
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out int n)) { monteCarloRuns = n; i++; }
    }
    else if (a == "--disasters" && i + 1 < args.Length) { disastersArg = args[++i]; }
    else if (a == "--preset" && i + 1 < args.Length) { presetArg = args[++i].ToLowerInvariant(); }
    else if (a == "--seed" && i + 1 < args.Length && int.TryParse(args[i + 1], out int s)) { seed = s; i++; }
}

var preset = presetArg switch
{
    "small" => WorldPreset.SmallTown,
    "large" => WorldPreset.LargeMetropolis,
    _ => WorldPreset.MediumCity
};

if (mode == "benchmark")
    RunBenchmark(preset, seed, disastersArg);
else if (mode == "montecarlo")
    RunMonteCarlo(preset, monteCarloRuns, disastersArg);
else
    RunSingleDemo(preset, seed, disastersArg);

static IDisasterModule[] ParseDisasters(string spec)
{
    var list = new List<IDisasterModule>();
    foreach (var token in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        switch (token.ToLowerInvariant())
        {
            case "fire":   list.Add(new FireDisasterModule()); break;
            case "plague": list.Add(new PlagueDisasterModule()); break;
            case "zombie": list.Add(new ZombieDisasterModule()); break;
            case "alien":  list.Add(new AlienInvasionModule()); break;
            case "war":    list.Add(new WarBombingModule()); break;
        }
    }
    if (list.Count == 0) list.Add(new FireDisasterModule());
    return list.ToArray();
}

static string FormatCountdown(float remainingHours) =>
    remainingHours >= 0f ? $"T-{remainingHours:F1}h" : $"T+{MathF.Abs(remainingHours):F1}h";

static void RunSingleDemo(WorldPreset preset, int seed, string disastersSpec)
{
    var config = WorldScaleConfig.FromPreset(preset, seed);
    var modules = ParseDisasters(disastersSpec);
    var engine = new SimulationEngine(config, modules);

    Console.WriteLine($"启动 3D AI 社会灾难沙盒 — 无头核心压测器 ({preset} | 种子 #{seed})");
    Console.WriteLine($"挂载灾难组合: {string.Join(" + ", modules.Select(m => m.Name))}\n");

    int step = 0;
    while (!engine.IsCompleted)
    {
        engine.Step(dtSec: 1.0f, simHoursPerSec: SimulationEngine.DefaultSimHoursPerSec);
        step++;
        if (step % 120 == 0)
        {
            int alive = engine.Agents.Count(a => a.IsAlive);
            int zombies = engine.Agents.Count(a => a.IsZombie);
            int deadlocked = engine.Roads.Edges.Count(e => e.IsDeadlocked);
            string zStr = zombies > 0 ? $" | 僵尸 {zombies}" : "";
            Console.WriteLine($"[{FormatCountdown(engine.RemainingCountdownHours),7}] 存活 {alive}/{config.PopulationCount}{zStr} | 混乱度 {engine.SocialChaosLevel * 100,4:F0}% | 死锁路段 {deadlocked}/{engine.Roads.Edges.Count}");
        }
    }

    Console.WriteLine();
    Console.WriteLine(engine.GenerateReport().FormatConsoleSummary());
}

static void RunBenchmark(WorldPreset preset, int seed, string disastersSpec)
{
    var config = WorldScaleConfig.FromPreset(preset, seed);
    var modules = ParseDisasters(disastersSpec);
    Console.WriteLine($"=== 性能 Benchmark ({preset}, {config.PopulationCount} NPC, {config.VehicleCount} 载具, 灾难: {disastersSpec}) ===");
    var engine = new SimulationEngine(config, modules);
    var times = new double[3600];
    var sw = new Stopwatch();

    for (int i = 0; i < times.Length; i++)
    {
        sw.Restart();
        engine.Step(dtSec: 1f / 20f, simHoursPerSec: SimulationEngine.DefaultSimHoursPerSec);
        sw.Stop();
        times[i] = sw.Elapsed.TotalMilliseconds;
    }

    Array.Sort(times);
    double avg = times.Average();
    double p99 = times[(int)(times.Length * 0.99)];
    Console.WriteLine($"平均单步耗时: {avg:F3} ms | P99 耗时: {p99:F3} ms | 验收阈值 (<2.0 ms): {(avg < 2.0 ? "PASS" : "CHECK")}");
}

static void RunMonteCarlo(WorldPreset preset, int runs, string disastersSpec)
{
    Console.WriteLine($"=== 蒙特卡洛稳定性压测: {runs} 局 ({preset} | 灾难: {disastersSpec}) ===");
    double rateSum = 0, deadlockSum = 0;
    int abandonedSum = 0, disasterWins = 0;

    for (int i = 0; i < runs; i++)
    {
        var cfg = WorldScaleConfig.FromPreset(preset, seed: 5000 + i);
        var engine = new SimulationEngine(cfg, ParseDisasters(disastersSpec));
        while (!engine.IsCompleted)
            engine.Step(dtSec: 1.5f, simHoursPerSec: SimulationEngine.DefaultSimHoursPerSec);

        var rep = engine.GenerateReport();
        rateSum += rep.SurvivalRatePercent;
        deadlockSum += rep.PeakRoadDeadlockPercent;
        abandonedSum += rep.AbandonedVehicles;
        if (rep.EndState == SimulationEndState.DisasterVictory) disasterWins++;
    }

    Console.WriteLine($"完成 {runs}/{runs} 局（零异常）| 灾难全灭胜: {disasterWins} 局 | 平均存活率: {rateSum / runs:F1}% | 平均峰值死锁: {deadlockSum / runs:F1}% | 平均弃车: {(double)abandonedSum / runs:F1} 辆");
}
