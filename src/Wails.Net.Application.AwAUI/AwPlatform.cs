using AwAUI.Desktop;
using AwAUI.Threading;
using AwAUI.UI;
using AwAUI.WebView.Desktop;
using Microsoft.Extensions.DependencyInjection;
using Wails.Net.Application.Dialogs;
using Wails.Net.Application.Hosting;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Options;
using Wails.Net.Application.Platform;
using Wails.Net.Application.Screens;
using Wails.Net.Application.Windows;

namespace Wails.Net.Application.AwAUI;

/// <summary>注册 Windows 可选自绘宿主，对应 Wails v3 application.go 的平台启动入口。</summary>
public static class AwPlatformExtensions
{
    /// <summary>在 AwAUI 的 UI 线程就绪后创建初始窗口。默认 WebView 平台无需调用此方法。</summary>
    public static DesktopApplicationBuilder UseAwAUI(this DesktopApplicationBuilder builder, Action<AwWindowManager> open)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(open);
        builder.Services.AddSingleton<IPlatformApp>(sp => new AwPlatform(sp, open));
        return builder;
    }
}

internal sealed class AwPlatform(IServiceProvider services, Action<AwWindowManager> open) : IHostedWindowPlatform
{
    private volatile IDispatcher? _dispatcher;
    private DesktopApplicationLifetime? _desktop;
    private AwWindowManager? _windows;
    private volatile bool _stopping;
    private int _thread;

    public string Name => "AwAUI.Windows";
    public bool SupportsNativeMessageChannel => true;
    public bool IsOnMainThread() => Environment.CurrentManagedThreadId == _thread;

    public int Run() => Run(static () => { });

    public int Run(Action ready)
    {
        _thread = Environment.CurrentManagedThreadId;
        var app = services.GetRequiredService<Application>();
        var builder = AwAppBuilder.Create();
        if (app.AssetServer is { } assets)
            builder.UseWebView(options => options.RegisterCustomScheme("app", new AwAssets(assets)));
        try
        {
            return builder.RunApplication(new Desktop(this, ready), []);
        }
        finally
        {
            _dispatcher = null;
            _windows?.ReleaseAll();
            _windows = null;
            _desktop = null;
        }
    }

    private sealed class Desktop(AwPlatform owner, Action ready) : global::AwAUI.UI.Application
    {
        public override void OnFrameworkInitializationCompleted()
        {
            owner.Initialize((DesktopApplicationLifetime)Lifetime!);
            ready();
        }
    }

    private void Initialize(DesktopApplicationLifetime desktop)
    {
        _desktop = desktop;
        _dispatcher = desktop.PlatformBackend!.Dispatcher;
        var app = services.GetRequiredService<Application>();
        if (app.Options.DisableQuitOnLastWindowClosed)
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _windows = new AwWindowManager(services, desktop, _dispatcher);
        open(_windows);
        if (_windows.Count == 0) throw new InvalidOperationException("请至少创建一个 AwAUI 初始窗口。");
        if (_stopping) Destroy();
    }

    public void DispatchOnMainThread(Action action)
    {
        if (IsOnMainThread()) action();
        else _dispatcher?.Post(action);
    }

    public void Destroy()
    {
        _stopping = true;
        _dispatcher?.Post(() => _desktop?.Shutdown());
    }

    public uint GetCurrentWindowId() => _windows?.ActiveId ?? 0;
    public void Show() => DispatchOnMainThread(() => _windows?.SetVisible(true));
    public void Hide() => DispatchOnMainThread(() => _windows?.SetVisible(false));
    public IWebviewWindowImpl CreateWebviewWindow(uint id, WebviewWindowOptions options) =>
        throw new NotSupportedException("AwAUI 宿主请使用 AwWindowManager.OpenHybrid。");

    // P1 暂未接入平台对话框和系统菜单，所有对话框按取消处理。
    public void SetApplicationMenu(Menu? menu) { }
    public void ShowAboutDialog(string name, string description, byte[]? icon) { }
    public void SetIcon(byte[]? icon) { }
    public void On(uint id) { }
    public void DispatchOnMainThread(uint id) { }
    public Screen? GetPrimaryScreen() => null;
    public Screen[] GetScreens() => [];
    public Dictionary<string, object?> GetFlags(ApplicationOptions options) => [];
    public bool IsDarkMode() => false;
    public string GetAccentColor() => "#000000";
    public Task<int> ShowMessageDialog(string title, string message, DialogStyle style, string[] buttons) => Task.FromResult(-1);
    public Task<string?> OpenFileDialog(OpenFileDialogOptions options) => Task.FromResult<string?>(null);
    public Task<string?> SaveFileDialog(SaveFileDialogOptions options) => Task.FromResult<string?>(null);
    public Task<string[]?> OpenMultipleFilesDialog(OpenFileDialogOptions options) => Task.FromResult<string[]?>(null);
}
