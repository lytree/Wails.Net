using AwAUI.Threading;
using AwAUI.UI;
using AwAUI.WebView;
using Microsoft.Extensions.DependencyInjection;
using WindowManager = Wails.Net.Application.Managers.WindowManager;
using WindowOptions = AwAUI.Platform.WindowOptions;

namespace Wails.Net.Application.AwAUI;

/// <summary>由 AwAUI 承载的应用窗口。ID 来自 Wails.Net 统一窗口注册表。</summary>
public sealed class AwWindow
{
    internal AwWindow(uint id, string name, Window window, AwEndpoint? endpoint)
    {
        Id = id;
        Name = name;
        Window = window;
        Endpoint = endpoint;
    }

    /// <summary>获取 Wails.Net 窗口 ID，用于定向事件。</summary>
    public uint Id { get; }
    /// <summary>获取用于权限和资源策略的窗口名称。</summary>
    public string Name { get; }
    /// <summary>获取仅可在 UI 线程操作的 AwAUI 窗口。</summary>
    public Window Window { get; }
    /// <summary>获取嵌入网页的控制器，纯自绘窗口返回 null。</summary>
    public WebViewController? Controller => Endpoint?.Controller;
    /// <summary>获取由 AssetServer 提供的入口页面地址。</summary>
    public Uri? Source => Endpoint?.Source;
    internal AwEndpoint? Endpoint { get; }
}

/// <summary>管理同一 STA 上的自绘和混合窗口，对应 Wails v3 window_manager.go 的窗口生命周期。</summary>
public sealed class AwWindowManager
{
    private readonly DesktopApplicationLifetime _desktop;
    private readonly IDispatcher _dispatcher;
    private readonly WindowManager _registry;
    private readonly Dictionary<uint, AwWindow> _windows = new();
    private volatile uint _activeId;

    internal AwWindowManager(IServiceProvider services, DesktopApplicationLifetime desktop, IDispatcher dispatcher)
    {
        Services = services;
        _desktop = desktop;
        _dispatcher = dispatcher;
        _registry = services.GetRequiredService<WindowManager>();
        _desktop.ActiveWindowChanged += w => _activeId = _windows.Values.FirstOrDefault(x => x.Window == w)?.Id ?? 0;
    }

    /// <summary>获取当前 Wails.Net 宿主的服务提供程序。</summary>
    public IServiceProvider Services { get; }
    /// <summary>获取窗口数量，须在 UI 线程读取。</summary>
    public int Count { get { VerifyAccess(); return _windows.Count; } }
    internal uint ActiveId => _activeId;

    /// <summary>在 UI 线程执行操作，允许从事件处理线程调用。</summary>
    public void Dispatch(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.Post(action);
    }

    /// <summary>在 UI 线程按名称查找窗口。</summary>
    public AwWindow? Find(string name)
    {
        VerifyAccess();
        return _windows.Values.FirstOrDefault(w => w.Name == name);
    }

    /// <summary>在 UI 线程创建纯自绘窗口，不创建网页或 IPC 端点。</summary>
    public AwWindow OpenNative(string name, WindowOptions options, Func<AwWindow, Node> content)
        => Open(name, options, content, null);

    /// <summary>在 UI 线程创建混合窗口。名称用于 app 协议的主机名，入口必须为本地相对路径。</summary>
    public AwWindow OpenHybrid(string name, WindowOptions options, Func<AwWindow, Node> content, string entry = "index.html")
        => Open(name, options, content, entry ?? throw new ArgumentNullException(nameof(entry)));

    private AwWindow Open(string name, WindowOptions options, Func<AwWindow, Node> content, string? entry)
    {
        VerifyAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(content);
        if (Find(name) != null) throw new InvalidOperationException($"窗口名称重复：{name}");
        if (entry != null && Services.GetRequiredService<Application>().AssetServer is null)
            throw new InvalidOperationException("混合窗口需要配置有效的 Assets.RootPath。");

        var window = new Window(options);
        var endpoint = entry == null ? null : new AwEndpoint(name, entry, _dispatcher, Services);
        uint? registered = null;
        try
        {
            var id = _registry.RegisterHostedWindow(name, () => Dispatch(() => window.Close()), endpoint);
            registered = id;
            var item = new AwWindow(id, name, window, endpoint);
            _windows.Add(id, item);
            window.Closed += _ => Release(id);
            window.Content = content(item) ?? throw new InvalidOperationException("窗口内容不能为空。");
            if (_desktop.MainWindow is null) _desktop.MainWindow = window;
            else window.Show();
            return item;
        }
        catch
        {
            if (registered is { } id) Release(id);
            else endpoint?.Dispose();
            throw;
        }
    }

    private void VerifyAccess()
    {
        if (!_dispatcher.CheckAccess()) throw new InvalidOperationException("请通过 Dispatch 在 UI 线程管理窗口。");
    }

    private void Release(uint id)
    {
        if (!_windows.Remove(id, out var item)) return;
        _registry.UnregisterHostedWindow(id);
        item.Endpoint?.Dispose();
        if (_activeId == id) _activeId = 0;
    }

    internal void ReleaseAll()
    {
        foreach (var id in _windows.Keys.ToArray()) Release(id);
    }

    internal void SetVisible(bool visible)
    {
        foreach (var item in _windows.Values.ToArray())
        {
            if (visible) item.Window.Show();
            else item.Window.Hide();
        }
    }
}
