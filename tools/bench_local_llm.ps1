param(
    [string]$BaseUrl = "http://127.0.0.1:47831/v1",
    [string]$Model = "qwen4-35b-a3b-ud-q4_k_xl",
    [int]$RequestsPerScenario = 4
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

Add-Type -AssemblyName System.Net.Http

$staticSysPrompt = @"
你是灾难沙盒中一名完全独立的AI灵魂(零外部干预)。第一原则是先保护自己活下去；有余力时按自身性格与职业决定是否帮更多人活下来。请结合job、me.body、traits、spatial.sectorHazard、spatial.shelters、recentEvents死讯争斗自主求生。
多元活路(完全自由)：①自建防空洞/防毒舱/抗寒营/防火堡(shelterAction)并囤粮坚守；②看清sectorHazard从南/东/西/北无灾出口携>=1.2天粮或有油车逃离灾区；③自造对症工具(craftTool，防毒/口罩/呼吸器请填高medical)；④单打独斗或交互共决推举KOL抱团。
严格仅输出单个纯JSON对象。
1)必写:id,monologue(<=24字真实推理),speech(<=20字喊话),chosenAction(LiveNormally/Evacuate/HoardSupplies/FortifyShelter/HelpOthers/LootSupplies/FleeDanger),followKolId(-1或activeKols.id),sticker,movePlan:{mode,targetNpcId,targetPos,landmark,style,reason}。
2)可选:shelterAction,craftTool,replyToId,aidAction,shareClue,crisisAction,studyCaseId,studyInsight,teachNpcId,becomeKol,doctrineName,manifesto,endorseNpcId,stepDownKol,diplomacy。
格式参考:{"id":5,"monologue":"同掩体人多缺统筹,推举工程师带队","speech":"@老周 推举你牵头统筹存粮!","chosenAction":"HelpOthers","followKolId":-1,"replyToId":3,"endorseNpcId":3,"sticker":"salute_rally","movePlan":{"mode":"hold","style":"road_orderly","reason":"同室商议分工"}}
"@

$csharp = @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public sealed class BenchResult
{
    public int Index;
    public double TtftMs;
    public double TotalMs;
    public int OutputChars;
    public bool Ok;
    public string Error;
}

public static class LocalLlmBench
{
    public static BenchResult[] RunScenario(string url, string model, string[] sysPrompts, string[] userPrompts, int maxParallel)
    {
        var handler = new HttpClientHandler { UseProxy = false };
        using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) })
        {
            var sem = new SemaphoreSlim(maxParallel, maxParallel);
            var tasks = new Task<BenchResult>[userPrompts.Length];

            for (int i = 0; i < userPrompts.Length; i++)
            {
                int idx = i;
                tasks[idx] = Task.Run(async () =>
                {
                    await sem.WaitAsync();
                    var sw = Stopwatch.StartNew();
                    double ttft = -1;
                    int chars = 0;
                    try
                    {
                        string sys = EscapeJson(sysPrompts[idx]);
                        string usr = EscapeJson(userPrompts[idx]);
                        string body = "{\"model\":\"" + EscapeJson(model) + "\",\"stream\":true,\"temperature\":0.68,\"max_tokens\":256,\"chat_template_kwargs\":{\"enable_thinking\":false},\"messages\":[{\"role\":\"system\",\"content\":\"" + sys + "\"},{\"role\":\"user\",\"content\":\"" + usr + "\"}]}";
                        using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                        {
                            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                            using (var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead))
                            {
                                if (!resp.IsSuccessStatusCode)
                                {
                                    sw.Stop();
                                    return new BenchResult { Index = idx, TotalMs = sw.Elapsed.TotalMilliseconds, Ok = false, Error = "HTTP " + (int)resp.StatusCode };
                                }
                                using (var stream = await resp.Content.ReadAsStreamAsync())
                                using (var reader = new StreamReader(stream, Encoding.UTF8))
                                {
                                    string line;
                                    while ((line = await reader.ReadLineAsync()) != null)
                                    {
                                        if (!line.StartsWith("data:")) continue;
                                        string d = line.Length > 5 ? line.Substring(5).Trim() : "";
                                        if (d == "[DONE]" || d.Length == 0) continue;
                                        if (d.Contains("\"content\":\""))
                                        {
                                            if (ttft < 0) ttft = sw.Elapsed.TotalMilliseconds;
                                            chars += 4;
                                        }
                                    }
                                }
                            }
                        }
                        sw.Stop();
                        if (ttft < 0) ttft = sw.Elapsed.TotalMilliseconds;
                        return new BenchResult { Index = idx, TtftMs = ttft, TotalMs = sw.Elapsed.TotalMilliseconds, OutputChars = chars, Ok = true };
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        return new BenchResult { Index = idx, TotalMs = sw.Elapsed.TotalMilliseconds, Ok = false, Error = ex.Message };
                    }
                    finally
                    {
                        sem.Release();
                    }
                });
            }
            Task.WaitAll(tasks);
            var res = new BenchResult[tasks.Length];
            for (int i = 0; i < tasks.Length; i++) res[i] = tasks[i].Result;
            return res;
        }
    }

    private static string EscapeJson(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
    }
}
"@

Add-Type -TypeDefinition $csharp -ReferencedAssemblies "System.Net.Http"

$endpoint = "$($BaseUrl.TrimEnd('/'))/chat/completions"
Write-Host "=== Benchmarking $endpoint ($Model), N=$RequestsPerScenario ==="

$userPrompts = @()
for ($i = 0; $i -lt $RequestsPerScenario; $i++) {
    $userPrompts += "{`"disaster`":`"深红噬光孢子潮`",`"phase`":`"灾前倒计时(还剩18.5小时)`",`"me`":{`"id`":$i,`"name`":`"市民$i`",`"job`":`"建筑工人`",`"foodDays`":3.2,`"hp`":1.0,`"myClues`":[`"城郊废弃信号塔铁门有灼蚀痕迹`",`"碳酸锂雾化可形成碱性阻断膜`"]},`"spatial`":{`"myPos`":[12,-34],`"myZone`":`"城市核心区`",`"sectorHazard`":`"全城暂稳`"}}"
}

function Run-Case([string]$Name, [string[]]$SysList, [int]$Parallel) {
    $swWall = [System.Diagnostics.Stopwatch]::StartNew()
    $results = [LocalLlmBench]::RunScenario($endpoint, $Model, $SysList, $userPrompts, $Parallel)
    $swWall.Stop()

    $okList = $results | Where-Object { $_.Ok }
    $avgTtft = if ($okList.Count -gt 0) { [math]::Round(($okList | Measure-Object TtftMs -Average).Average, 0) } else { -1 }
    $avgGen  = if ($okList.Count -gt 0) { [math]::Round(($okList | ForEach-Object { $_.TotalMs - $_.TtftMs } | Measure-Object -Average).Average, 0) } else { -1 }
    $avgTot  = if ($okList.Count -gt 0) { [math]::Round(($okList | Measure-Object TotalMs -Average).Average, 0) } else { -1 }
    $wallSec = [math]::Round($swWall.Elapsed.TotalSeconds, 2)
    $rpm     = if ($wallSec -gt 0) { [math]::Round($okList.Count / $wallSec * 60.0, 2) } else { 0 }

    Write-Host ("[{0}] OK={1}/{2} | AvgTTFT={3}ms | AvgGen={4}ms | AvgTotal={5}ms | Wall={6}s | Throughput={7} req/min" -f $Name, $okList.Count, $results.Count, $avgTtft, $avgGen, $avgTot, $wallSec, $rpm)
    foreach ($r in $results) {
        if ($r.Ok) {
            Write-Host ("   #{0}: TTFT={1:F0}ms, Gen={2:F0}ms, Total={3:F0}ms" -f $r.Index, $r.TtftMs, ($r.TotalMs - $r.TtftMs), $r.TotalMs)
        } else {
            Write-Host ("   #{0}: FAIL ({1}) {2:F0}ms" -f $r.Index, $r.Error, $r.TotalMs)
        }
    }
}

# 场景1: 旧版动态变化 System Prompt (模拟 KV Prefix Cache 每次失效) + 1 并发
$dynSysList = @()
for ($i = 0; $i -lt $RequestsPerScenario; $i++) {
    $dynSysList += $staticSysPrompt + "`n动态变体字段#$i`: 仅当角色状态变化时附加说明($i)。"
}
Run-Case "DynamicSys_Parallel1" $dynSysList 1

# 场景2: 新版字节级固定 System Prompt (命中 KV Prefix Cache) + 1 并发
$fixedSysList = @()
for ($i = 0; $i -lt $RequestsPerScenario; $i++) { $fixedSysList += $staticSysPrompt }
Run-Case "StaticSys_Parallel1" $fixedSysList 1

# 场景3: 新版字节级固定 System Prompt + 2 并发
Run-Case "StaticSys_Parallel2" $fixedSysList 2
