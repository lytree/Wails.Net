using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using AwAUI.WebView.Desktop;
using WScreen = Wails.Net.Application.Screens.Screen;
using Microsoft.Extensions.DependencyInjection;
using Wails.Net.Application.Dialogs;
using Wails.Net.Application.Hosting;
using Wails.Net.Application.Managers;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Options;
using Wails.Net.Application.Platform;
using Wails.Net.Application.Screens;
using Wails.Net.Application.Windows;

namespace Wails.Net.Application.AwAUI;

/// <summary>注册跨平台 AwAUI 自绘宿主（Windows / Linux / macOS），对应 Wails v3 application.go 的平台启动入口。</summary>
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

internal sealed partial class AwPlatform(IServiceProvider services, Action<AwWindowManager> open) : IHostedWindowPlatform
{
    private volatile IDispatcher? _dispatcher;
    private DesktopApplicationLifetime? _desktop;
    private AwWindowManager? _windows;
    private volatile bool _stopping;
    private int _thread;
    private ISystemTrayManager? _trays;
    private IClipboardManager? _clipboard;
    private readonly WindowsSingleInstance _singleInstance = new();

#if WINDOWS
    private DCompLiveWebViewBackend? _liveBackend;
#endif

    public bool AcquireSingleInstanceLock(string uniqueId) => _singleInstance.Acquire(uniqueId);
    public void NotifySingleInstance(string[] args) => _singleInstance.Notify(args);
    public void ReleaseSingleInstanceLock() => _singleInstance.Dispose();

    public ISystemTrayManager? SystemTrayManager => _trays;
    public IClipboardManager ClipboardManager =>
        _clipboard ?? throw new InvalidOperationException("平台尚未初始化。");

    public string Name => OperatingSystem.IsWindows() ? "AwAUI.Windows"
        : OperatingSystem.IsMacOS() ? "AwAUI.macOS" : "AwAUI.Linux";
    public bool SupportsNativeMessageChannel => true;
    public bool IsOnMainThread() => Environment.CurrentManagedThreadId == _thread;

    public int Run() => Run(static () => { });

    public int Run(Action ready)
    {
        _thread = Environment.CurrentManagedThreadId;
        AwDesktopBackends.RegisterCurrentPlatform();
        var app = services.GetRequiredService<Application>();
        var builder = AwAppBuilder.Create();
#if WINDOWS
        if (IsLiveCompositionRequested())
        {
            _liveBackend = new DCompLiveWebViewBackend();
            builder.UseWebView(options =>
            {
                options.CustomBackend = _liveBackend;
                if (app.AssetServer is not null) options.RegisterCustomScheme("app", new UnboundAssets());
            });
        }
        else if (app.AssetServer is not null)
            builder.UseWebView(options => options.RegisterCustomScheme("app", new UnboundAssets()));
#else
        if (app.AssetServer is not null)
            builder.UseWebView(options => options.RegisterCustomScheme("app", new UnboundAssets()));
#endif
        try
        {
            return builder.RunApplication(new Desktop(this, ready), []);
        }
        finally
        {
            _closed.Cancel();
            ReleaseSingleInstanceLock();
            if (_trays is IDisposable disposableTrays) disposableTrays.Dispose();
            _menuBridge?.Destroy();
            _dispatcher = null;
            _windows?.ReleaseAll();
            _windows = null;
            _desktop = null;
#if WINDOWS
            _liveBackend = null;
#endif
        }
    }

#if WINDOWS
    internal bool LiveCompositionActive => _liveBackend is not null;
    internal static bool IsLiveCompositionRequested() =>
        !string.Equals(Environment.GetEnvironmentVariable("AWAUI_LIVE_COMPOSITION"), "0", StringComparison.Ordinal) &&
        !string.Equals(Environment.GetEnvironmentVariable("AWAUI_LIVE_COMPOSITION"), "false", StringComparison.OrdinalIgnoreCase);
#else
    internal bool LiveCompositionActive => false;
#endif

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
        PlatformServices Services() => new(_desktop?.PlatformBackend);
        _clipboard = CreatePlatformClipboard(Services);
#if WINDOWS
        _trays = new WindowsApplicationExtensions.WindowsSystemTrayManager();
#else
        _trays = new AwCrossPlatformTrayManager(Services, _dispatcher);
#endif
#if WINDOWS
        if (_trays is WindowsApplicationExtensions.WindowsSystemTrayManager windowsTrays)
            windowsTrays.ListenForSystemChanges();
#endif
        _singleInstance.Start(this);
        var app = services.GetRequiredService<Application>();
        if (app.Options.DisableQuitOnLastWindowClosed)
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _windows = new AwWindowManager(services, desktop, _dispatcher);
        if (app.ThemeMode != ThemeMode.System) SetThemeMode(app.ThemeMode);
        desktop.WindowOpened += _ => RefreshMenu();
        ApplyMenu();
        open(_windows);
        if (_windows.Count == 0) throw new InvalidOperationException("请至少创建一个 AwAUI 初始窗口。");
        if (_stopping) Destroy();
    }

    private IClipboardManager CreatePlatformClipboard(Func<PlatformServices> services)
    {
#if WINDOWS
        return new global::Wails.Net.Application.Clipboard.WindowsClipboard();
#else
        return new AwCrossPlatformClipboard(services);
#endif
    }

    public void DispatchOnMainThread(Action action)
    {
        if (IsOnMainThread()) action();
        else _dispatcher?.Post(action);
    }

    public void Destroy()
    {
        _stopping = true;
        _closed.Cancel();
        _dispatcher?.Post(() => _desktop?.Shutdown());
    }

    public uint GetCurrentWindowId() => _windows?.ActiveId ?? 0;
    public void Show() => DispatchOnMainThread(() => _windows?.SetVisible(true));
    public void Hide() => DispatchOnMainThread(() => _windows?.SetVisible(false));
    public IWebviewWindowImpl CreateWebviewWindow(uint id, WebviewWindowOptions options) =>
        throw new NotSupportedException("AwAUI 宿主请使用 AwWindowManager.OpenHybrid。");

    // 未支持的可选平台操作保留兼容空实现。
    public void SetIcon(byte[]? icon) { }
    public void On(uint id) { }
    public void DispatchOnMainThread(uint id) { }
    public WScreen? GetPrimaryScreen() => GetScreens().FirstOrDefault(x => x.IsPrimary);
    public WScreen[] GetScreens() => AwSystemServices.GetScreens(new PlatformServices(_desktop?.PlatformBackend));

    public Dictionary<string, object?> GetFlags(ApplicationOptions options) => new(StringComparer.Ordinal)
    {
        ["Platform"] = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
        ["WindowHost"] = "awaui",
        ["MultipleWebViews"] = true,
        ["SingleInstance"] = options.SingleInstance,
        ["SystemTray"] = _trays is not null,
#if WINDOWS
        ["WebViewOverlayMode"] = LiveCompositionActive ? "live" : "snapshot",
        ["LiveWebViewComposition"] = LiveCompositionActive
#else
        ["WebViewOverlayMode"] = "native-overlay",
        ["LiveWebViewComposition"] = false
#endif
    };

    public bool IsDarkMode() => AwSystemServices.IsDarkMode(new PlatformServices(_desktop?.PlatformBackend));

    public void SetThemeMode(ThemeMode mode)
    {
        var theme = mode switch
        {
            ThemeMode.Light => global::AwAUI.Platform.WindowTheme.Light,
            ThemeMode.Dark => global::AwAUI.Platform.WindowTheme.Dark,
            _ => global::AwAUI.Platform.WindowTheme.System
        };
        DispatchOnMainThread(() => _windows?.SetTheme(theme));
    }

    public string GetAccentColor() => AwSystemServices.AccentColor(new PlatformServices(_desktop?.PlatformBackend));
}
