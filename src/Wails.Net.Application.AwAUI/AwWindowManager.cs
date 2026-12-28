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
    internal AwWindow(uint id, string name, Window window, IReadOnlyList<AwWebView> views)
    {
        Id = id;
        Name = name;
        Window = window;
        Views = views;
    }

    /// <summary>获取 Wails.Net 窗口 ID，用于定向事件。</summary>
    public uint Id { get; }
    /// <summary>获取用于权限和资源策略的窗口名称。</summary>
    public string Name { get; }
    /// <summary>获取仅可在 UI 线程操作的 AwAUI 窗口。</summary>
    public Window Window { get; }
    /// <summary>获取嵌入网页的控制器，纯自绘窗口返回 null。</summary>
    public WebViewController? Controller => Views.FirstOrDefault()?.Controller;
    /// <summary>获取由 AssetServer 提供的入口页面地址。</summary>
    public Uri? Source => Views.FirstOrDefault()?.Source;
    /// <summary>同一原生窗口中的网页端点；每个端点使用独立的 Wails ID 与本地源。</summary>
    public IReadOnlyList<AwWebView> Views { get; }
}

/// <summary>混合窗口中的单个网页配置，Name 必须为全局唯一的小写 DNS 主机名。</summary>
public sealed record AwWebViewOptions(string Name, string Entry = "index.html");

/// <summary>混合窗口中的独立网页端点，ID 用于权限、事件、取消及通道隔离。</summary>
public sealed class AwWebView
{
    internal AwWebView(uint id, string name, AwEndpoint endpoint)
    {
        Id = id;
        Name = name;
        Endpoint = endpoint;
    }

    /// <summary>网页端点的 Wails ID。</summary>
    public uint Id { get; }
    /// <summary>网页端点名称及本地源主机名。</summary>
    public string Name { get; }
    /// <summary>仅在 UI 线程操作的控制器。</summary>
    public WebViewController Controller => Endpoint.Controller;
    /// <summary>本地入口地址。</summary>
    public Uri Source => Endpoint.Source;
    internal AwEndpoint Endpoint { get; }
}
/// <summary>管理同一 STA 上的自绘和混合窗口，对应 Wails v3 window_manager.go 的窗口生命周期。</summary>
public sealed class AwWindowManager
{
    private readonly DesktopApplicationLifetime _desktop;
    private readonly IDispatcher _dispatcher;
    private readonly WindowManager _registry;
    private readonly Dictionary<uint, AwWindow> _windows = new();
    private volatile uint _activeId;
    private global::AwAUI.Platform.WindowTheme? _themeOverride;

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

    internal AwWindow? FindByWindow(Window window) => _windows.Values.FirstOrDefault(w => w.Window == window);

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
        => Open(name, options, content, []);

    /// <summary>在 UI 线程创建混合窗口。名称用于 app 协议的主机名，入口必须为本地相对路径。</summary>
    public AwWindow OpenHybrid(string name, WindowOptions options, Func<AwWindow, Node> content, string entry = "index.html")
        => Open(name, options, content, [new(name, entry ?? throw new ArgumentNullException(nameof(entry)))]);

    /// <summary>创建同窗多个网页。首个网页名称须等于窗口名，其余网页名称全局唯一；关闭任一逻辑端点将关闭所属原生窗口。</summary>
    public AwWindow OpenMultiHybrid(string name, WindowOptions options, IReadOnlyList<AwWebViewOptions> views, Func<AwWindow, Node> content)
    {
        ArgumentNullException.ThrowIfNull(views);
        if (views.Count < 2 || views[0] is null || views[0].Name != name)
            throw new ArgumentException("至少两个网页，且首个网页名称必须等于窗口名称。", nameof(views));
        return Open(name, options, content, views);
    }

    private AwWindow Open(string name, WindowOptions options, Func<AwWindow, Node> content, IReadOnlyList<AwWebViewOptions> views)
    {
        VerifyAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(content);
        if (Find(name) != null) throw new InvalidOperationException($"窗口名称重复：{name}");
        if (views.Count != 0 && Services.GetRequiredService<Application>().AssetServer is null)
            throw new InvalidOperationException("混合窗口需要配置有效的 Assets.RootPath。");
        if (views.Any(v => v is null) || views.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count() != views.Count)
            throw new ArgumentException("同一窗口内的网页名称不可重复。", nameof(views));

        var window = new Window(options);
        if (_themeOverride is { } theme) window.Theme = theme;
        var endpoints = new List<AwWebView>();
        uint? registered = null;
        try
        {
            if (views.Count == 0)
                registered = _registry.RegisterHostedWindow(name, () => Dispatch(() => window.Close()));
            foreach (var view in views)
            {
                var endpoint = new AwEndpoint(view.Name, view.Entry, _dispatcher, Services);
                uint id;
                try
                {
                    id = _registry.RegisterHostedWindow(view.Name, () => Dispatch(() => window.Close()), endpoint);
                }
                catch
                {
                    endpoint.Dispose();
                    throw;
                }
                endpoints.Add(new AwWebView(id, view.Name, endpoint));
                registered ??= id;
                var application = Services.GetRequiredService<Application>();
                endpoint.Controller.RegisterResourceHandler("app", new AwAssets(application, id, endpoint.Source, endpoint.Closed));
                endpoint.Controller.NavigationStarting += e =>
                {
                    if (e.Uri == endpoint.Source) application.BeginWindowNavigation(id);
                };
            }
            var ownerId = registered!.Value;
            var item = new AwWindow(ownerId, name, window, endpoints.AsReadOnly());
            _windows.Add(ownerId, item);
            window.Closed += _ => Release(ownerId);
            window.Content = content(item) ?? throw new InvalidOperationException("窗口内容不能为空。");
            if (_desktop.MainWindow is null) _desktop.MainWindow = window;
            else window.Show();
            return item;
        }
        catch
        {
            if (registered is { } id && _windows.ContainsKey(id)) Release(id);
            else
            {
                if (views.Count == 0 && registered is { } nativeId) _registry.UnregisterHostedWindow(nativeId);
                foreach (var view in endpoints)
                {
                    _registry.UnregisterHostedWindow(view.Id);
                    view.Endpoint.Dispose();
                }
            }
            if (window.IsShown && !window.IsClosed) window.Close();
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
        if (item.Views.Count == 0) _registry.UnregisterHostedWindow(id);
        foreach (var view in item.Views)
        {
            _registry.UnregisterHostedWindow(view.Id);
            view.Endpoint.Dispose();
        }
        if (_activeId == id) _activeId = 0;
    }

    internal void ReleaseAll()
    {
        foreach (var id in _windows.Keys.ToArray()) Release(id);
    }

    internal void SetTheme(global::AwAUI.Platform.WindowTheme theme)
    {
        VerifyAccess();
        _themeOverride = theme;
        foreach (var item in _windows.Values.ToArray()) item.Window.Theme = theme;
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
