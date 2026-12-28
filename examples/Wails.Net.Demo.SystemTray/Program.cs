using Wails.Net.Plugins.Tray;
using Wails.Net.Plugins.Notification;
// Demo: Wails.Net.Demo.SystemTray
// 目的：演示系统托盘（SystemTray）能力。
// 通过 ISystemTrayManager.CreateSystemTray 创建托盘实例，
// 使用 Menu 构建右键菜单（显示窗口、隐藏窗口、发送通知、退出），
// 订阅 ISystemTrayImpl.OnTrayClick 处理托盘左键点击事件，
// 通过框架 NotificationService 发送托盘通知，
// 同时通过 TrayPlugin 暴露 tray.* 命令到前端，
// TrayLogService 维护事件历史并广播 tray:clicked 事件到前端。

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wails.Net.Application;
using Wails.Net.Application.Hosting;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Options;
using Wails.Net.Application.Plugins;

using Wails.Net.Application.Services;
using Wails.Net.Demo.SystemTray.Services;
using Wails.Net.Plugins.Notification.Services;

// 创建桌面应用构建器
// 通过 DebugMode 统一判定当前模式（优先级：WAILS_DEBUG > --debug > .NET 环境变量）
var isDebugMode = DebugMode.IsEnabled(args);

var builder = DesktopApplicationBuilder.CreateBuilder(args);

// 配置应用选项
builder.Configure(options =>
{
    options.ApplicationName = "Wails.Net Demo - SystemTray";
    options.Assets.RootPath = "frontend";
    options.Assets.DefaultDocument = "index.html";
    options.Assets.EnableSpaFallback = true;
});

// 注册绑定服务
builder.Services.AddSingleton<TrayLogService>();
builder.Services.AddSingleton<NotificationService>();

// 启用内置 TrayPlugin（提供 tray.setIcon / tray.setLabel / tray.show / tray.hide 等命令）
builder.UsePlugin<TrayPlugin>();
// 启用内置 NotificationPlugin（用于发送托盘通知）
builder.UsePlugin<NotificationPlugin>();

// 配置日志级别（Debug 模式输出更详细日志，Release 模式仅 Information 以上）
builder.Logging.SetMinimumLevel(isDebugMode ? LogLevel.Debug : LogLevel.Information);
builder.Logging.AddFilter("Microsoft", isDebugMode ? LogLevel.Information : LogLevel.Warning);

// 使用平台工厂自动检测并注册平台实现
builder.UseWailsPlatform();

// 构建应用实例
var desktopApp = builder.Build();
var app = desktopApp.Application;

// 注册绑定
var trayLogService = app.RegisterBindings<TrayLogService>();

// 应用启动后创建主窗口和系统托盘
app.Options.OnAfterStart = () =>
{
    // 创建主窗口
    var mainWindow = app.CreateWebviewWindow(new WebviewWindowOptions
    {
        Name = "main",
        Title = isDebugMode ? "Wails.Net Demo - SystemTray (Debug)" : "Wails.Net Demo - SystemTray",
        Width = 1000,
        Height = 700,
    });

    // Debug 模式：窗口创建后自动打开 DevTools（延迟等待 WebView2 初始化完成）
    if (isDebugMode)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            try
            {
                mainWindow.OpenDevTools();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Demo] DevTools 打开失败：{ex.Message}");
            }
        });
    }

    // 创建系统托盘（使用内置示例图标，32×32 PNG，跨平台无需 System.Drawing.Common）
    var iconBytes = CreateSampleIconBytes();
    var manager = app.SystemTrayManager;
    if (manager is null)
    {
        trayLogService.RecordEvent("error", "SystemTrayManager 未注入，无法创建托盘");
        return;
    }

    var tray = manager.CreateSystemTray(iconBytes);
    manager.SetTooltip(tray, "Wails.Net SystemTray Demo");
    manager.SetLabel(tray, "Wails.Net");

    // 订阅托盘左键点击事件：显示主窗口并记录
    tray.OnTrayClick += () =>
    {
        trayLogService.RecordEvent("click", "托盘左键点击");
        var window = app.GetWindowByName("main");
        window?.Show();
        window?.Focus();
        app.Events.Emit("tray:clicked", new { button = "left", time = DateTime.Now.ToString("HH:mm:ss") });
    };

    // 构建托盘右键菜单：显示窗口 / 隐藏窗口 / 发送通知 / 退出
    // 使用完全限定名消除 System.Windows.Forms.Menu 与 Wails.Net.Application.Menus.Menu 的歧义（CS0104）
    var menu = new Wails.Net.Application.Menus.Menu();
    menu.AddMenuItem("显示窗口", () =>
    {
        trayLogService.RecordEvent("menu", "显示窗口");
        var window = app.GetWindowByName("main");
        window?.Show();
        window?.Focus();
    });
    menu.AddMenuItem("隐藏窗口", () =>
    {
        trayLogService.RecordEvent("menu", "隐藏窗口");
        app.GetWindowByName("main")?.Hide();
    });
    menu.AddSeparator();
    menu.AddMenuItem("发送通知", () =>
    {
        trayLogService.RecordEvent("menu", "发送通知");
        // 使用框架 NotificationService 发送系统通知
        var notifier = desktopApp.Services.GetService<NotificationService>();
        notifier?.SendNotification("Wails.Net 托盘通知", "您点击了托盘菜单中的「发送通知」项");
    });
    menu.AddSeparator();
    menu.AddMenuItem("退出", () =>
    {
        trayLogService.RecordEvent("menu", "退出");
        app.Quit();
    });
    manager.SetMenu(tray, menu);

    // 显示托盘
    manager.Show(tray);

    // 将托盘实例写入 TrayHolder，供 TrayPlugin 的 tray.* 命令操作
    desktopApp.Services.GetRequiredService<TrayHolder>().ActiveTray = tray;

    trayLogService.RecordEvent("info", "系统托盘已创建并显示");
};

static byte[] CreateSampleIconBytes() => Convert.FromBase64String(
    "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAYAAABzenr0AAAAo0lEQVR4nN2Tyw2AMAxDOwNbsi4LwRWVNI3jpB8i9YJp3pMRpew+x3ndQ2HWMw0cKsKAaZFIOCyRATdLZMJNElMF6hff4wFp99cTQBewAh8J7xLm3v4C3gwS0Jahz5sCnjql8Xw2dwPSuBtAW6gBWvZvASSnBSSINTMJeP8GJFfh1haijigwSqIJX0IgW6ILz5QwwzMkYHiUCAVmRELBPSlmwQN+FyQG4E2Y1AAAAABJRU5ErkJggg==");

await desktopApp.RunAsync();
