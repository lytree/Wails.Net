using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Wails.Net.Application.AwAUI;
using Wails.Net.Application.Hosting;
using App = Wails.Net.Application.Application;

namespace HybridDemo;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var platformSmoke = args.Contains("--platform-smoke");
        var shutdownSmoke = args.Contains("--shutdown-smoke");
        var smoke = args.Contains("--smoke") || platformSmoke || shutdownSmoke;
        var native = args.Contains("--native") || platformSmoke || shutdownSmoke;
        var builder = DesktopApplicationBuilder.CreateBuilder(args.Except(["--smoke", "--native", "--platform-smoke", "--shutdown-smoke"]).ToArray());
        builder.Configure(options =>
        {
            options.ApplicationName = "Wails.Net Hybrid";
            options.AssetsDirectory = string.Empty;
            if (!native) options.Assets.RootPath = "frontend";
            options.Assets.EnableSpaFallback = false;
        });
        builder.Services.AddSingleton<GreetingService>();
        var checks = new HybridChecks(smoke);
        builder.UseAwAUI(windows =>
        {
            var app = windows.Services.GetRequiredService<App>();
            var service = windows.Services.GetRequiredService<GreetingService>();
            if (native)
            {
                var window = OpenSettings(windows, service);
                if (shutdownSmoke) window.Window.Opened += opened => opened.Host!.Dispatcher!.Post(() => checks.CheckShutdown(windows, window, app));
                else if (platformSmoke) window.Window.Opened += opened => opened.Host!.Dispatcher!.Post(() => _ = checks.CheckPlatformAsync(windows, window, app));
                else if (smoke) window.Window.Opened += _ => checks.CheckNative(windows, window, app);
                return;
            }

            windows.OpenHybrid("workspace", new WindowOptions
            {
                Title = "Wails.Net  /  AwAUI 混合工作台", Size = new Size(1000, 660)
            }, window => new Workspace(windows, window, app, service, checks));
        });

        var desktop = builder.Build();
        desktop.Application.RegisterBindings<GreetingService>();
        var exit = await desktop.RunAsync();
        var remaining = desktop.Application.NativeIpcTransport?.RegisteredWindowCount;
        Console.WriteLine($"[Hybrid] IPC endpoints after close: {remaining}");
        return exit == 0 && remaining == 0 && checks.Completed ? 0 : 1;
    }

    internal static AwWindow OpenSettings(AwWindowManager windows, GreetingService service)
        => windows.Find("settings") ?? windows.OpenNative("settings", new WindowOptions
        {
            Title = "AwAUI · 自绘窗口", Size = new Size(400, 240)
        }, window => new Div
        {
            Style = "padding:32px;display:flex;flex-direction:column;gap:18px;color:#173632;background-color:#f2f5f4;height:100%;",
            Children =
            [
                new Text(service.Greet("AwAUI")) { Style = "font-size:24px;font-weight:700;" },
                new Text($"窗口 #{window.Id} · 直接调用 DI 服务，无网页端点"),
                new global::AwAUI.Controls.Button { OnClick = _ => window.Window.Close(), Children = [new Text("关闭")] }
            ]
        });
}
