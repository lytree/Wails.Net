using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Wails.Net.Application.Hosting;
using Wails.Net.Application.Webview;

// 由发布 CI 在仓库之外编译，仅引用本次生成的 Wails.Net.Sdk。
var builder = DesktopApplicationBuilder.CreateBuilder(args);
builder.UseWailsPlatform();

// 只度量托管 IPC 管线和响应序列化，排除 WebView 初始化与用户命令的影响。
var pipeline = new WebviewRequestPipeline(
    (body, _, _, _) => Task.FromResult<object>(body),
    (_, _, _) => throw new InvalidOperationException("IPC 请求误入资源管线"));
var request = new WebviewRequest { Method = "POST", Path = "/wails/call", WindowId = 1, RequestBody = "{}" };
const int count = 10000;
var timings = new double[7];
var allocations = new long[7];
for (var round = -1; round < timings.Length; round++)
{
    var start = Stopwatch.GetTimestamp();
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < count; i++)
    {
        var result = pipeline.HandleAsync(request);
        if (!result.IsCompletedSuccessfully || result.Result.StatusCode != 200)
        {
            throw new InvalidOperationException("同步 IPC 回显未正常完成，无法统计单线程分配量。");
        }
    }
    if (round >= 0)
    {
        allocations[round] = (GC.GetAllocatedBytesForCurrentThread() - before) / count;
        timings[round] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / count;
    }
}

Array.Sort(timings);
Array.Sort(allocations);
var report = $"托管 IPC 回显中位数 {timings[3]:F3} μs/次，分配 {allocations[3]} 字节/次";
Console.WriteLine(report);
if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
{
    File.AppendAllText(summary, report + Environment.NewLine);
}

CheckBudget("IPC_BUDGET_US", timings[3]);
CheckBudget("IPC_ALLOC_BUDGET_BYTES", allocations[3]);

static void CheckBudget(string variable, double value)
{
    if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } budget
        && value > double.Parse(budget, CultureInfo.InvariantCulture))
    {
        throw new InvalidOperationException($"{variable} 超出预算 {budget}，实测 {value}");
    }
}
