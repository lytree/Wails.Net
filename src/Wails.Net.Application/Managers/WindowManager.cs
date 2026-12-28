using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Options;
using Wails.Net.Application.Platform;
using Wails.Net.Application.Transport;
using Wails.Net.Application.Windows;
using Wails.Net.Events;

namespace Wails.Net.Application.Managers;

/// <summary>
/// 窗口管理器，负责窗口的创建、销毁和查询。
/// 对应 Wails v3 Go 版本中的 windowManager。
/// </summary>
public class WindowManager : IWindowManager, IPlatformWindowAccessor
{
    /// <summary>
    /// 窗口字典，按 ID 索引。
    /// </summary>
    private readonly ConcurrentDictionary<uint, WebviewWindow> _windows = new();
    private readonly ConcurrentDictionary<uint, (string Name, Action Close, bool HasEndpoint)> _hosted = new();

    /// <summary>
    /// 窗口名称字典，按名称索引（用于按名称查找）。
    /// </summary>
    private readonly ConcurrentDictionary<string, uint> _windowNames = new();

    /// <summary>
    /// 下一个窗口 ID（线程安全递增）。
    /// </summary>
    private uint _nextWindowId = 1;

    /// <summary>
    /// 平台应用实例。
    /// </summary>
    private IPlatformApp? _platformApp;

    /// <summary>
    /// Application 引用注入（R1-3），用于访问 <see cref="Application.AssetServer"/>、
    /// <see cref="Application.RegisterWindowCsp"/> 等 facade API。
    /// R1-3 之前通过 <see cref="Application.Get"/> 静态访问，违反 DI 原则；
    /// 此字段允许构造期或后置注入 Application 实例。
    /// </summary>
    private Application? _application;

    /// <summary>
    /// 诊断日志记录器；为 null 时不影响任何窗口管理行为。
    /// </summary>
    private readonly ILogger<WindowManager>? _logger;

    /// <summary>
    /// 使用指定的平台应用构造 WindowManager 实例。
    /// 可传入 <c>null</c>（Server 模式或 DI 容器路径下 platformApp 后置注入场景）。
    /// R1-2：允许构造后通过 <see cref="SetPlatformApp"/> 注入平台应用，
    /// 由 <c>Application.SetPlatformApp</c> 在已知 platformApp 时统一调用，
    /// 避免 <see cref="Wails.Net.Application.Application"/> 同时持有两套窗口注册表。
    /// </summary>
    /// <param name="platformApp">平台应用实例，可为 null（Server 模式或 DI 路径）。</param>
    /// <param name="application">Application 实例，可为 null；非 null 时用于窗口级 CSP 与原生 IPC 注册。</param>
    /// <param name="logger">诊断日志记录器，可为 null（无日志降级）。</param>
    public WindowManager(IPlatformApp? platformApp, Application? application = null, ILogger<WindowManager>? logger = null)
    {
        _platformApp = platformApp;
        _application = application;
        _logger = logger;
        // RH-WIN-02 终态：平台层通过本管理器查询窗口，不再自持窗口字典。
        _platformApp?.AttachWindowAccessor(this);
    }

    /// <summary>
    /// 设置或替换平台应用实例。
    /// R1-2：用于 <c>Application.SetPlatformApp</c> 在已知 platformApp 时注入，
    /// 避免 <see cref="Wails.Net.Application.Application"/> 同时持有两套窗口注册表。
    /// 正常初始化顺序下 platformApp 在构造时已传入；此方法仅在 DI 容器路径下 platformApp 为 null 时调用。
    /// </summary>
    /// <param name="platformApp">平台应用实例。</param>
    public void SetPlatformApp(IPlatformApp platformApp)
    {
        _platformApp = platformApp;
        // RH-WIN-02 终态：DI 路径下 platformApp 后置注入时同样需要绑定窗口查询入口。
        _platformApp.AttachWindowAccessor(this);
        _logger?.LogDebug("平台应用已注入 WindowManager：{PlatformApp}", platformApp.GetType().Name);
    }

    /// <summary>
    /// 枚举所有已完成平台创建并回填实现的窗口（RH-WIN-02 终态）。
    /// <para>
    /// 平台层（<see cref="IPlatformApp"/> 实现）通过此方法遍历窗口执行原生操作，
    /// 不再各自维护 <c>Dictionary&lt;uint, XxxWebviewWindow&gt;</c>。
    /// 返回快照并按窗口 ID 升序排列：平台侧"取第一个窗口"（主窗口/当前窗口回退）因此有确定语义，
    /// 不再依赖 <see cref="ConcurrentDictionary{TKey,TValue}"/> 的枚举顺序。
    /// </para>
    /// </summary>
    /// <returns>平台窗口实现只读快照（ID 升序）；无窗口时返回空列表。</returns>
    public IReadOnlyList<IWebviewWindowImpl> EnumeratePlatformWindows()
    {
        if (_windows.IsEmpty)
        {
            return [];
        }

        var result = new List<IWebviewWindowImpl>(_windows.Count);
        foreach (var window in _windows.Values)
        {
            if (window.Impl is { } impl)
            {
                result.Add(impl);
            }
        }

        if (result.Count == 0)
        {
            return [];
        }

        result.Sort(static (left, right) => left.Id.CompareTo(right.Id));
        return result;
    }

    /// <summary>
    /// 设置或替换 Application 引用（R1-3）。
    /// 用于 <c>Application</c> 在 DI 路径下替换 WindowManager 实例时同步注入 Application 引用，
    /// 避免 WindowManager 内部回退到 <see cref="Application.Get"/> 静态访问。
    /// </summary>
    /// <param name="application">Application 实例。</param>
    public void SetApplication(Application application)
    {
        _application = application;
    }

    /// <summary>
    /// 获取所有窗口的只读列表。
    /// </summary>
    public IReadOnlyList<WebviewWindow> AllWindows => _windows.Values.ToList().AsReadOnly();

    /// <summary>
    /// 获取当前窗口数量。
    /// </summary>
    public int Count => _windows.Count + _hosted.Count;

    /// <summary>解析传统网页窗口或可选宿主窗口的名称，用于窗口权限检查。</summary>
    public string? GetWindowName(uint id) =>
        _hosted.TryGetValue(id, out var hosted) ? hosted.Name : GetWindow(id)?.Name;

    /// <summary>为平台宿主管理的窗口分配统一 ID。纯自绘窗口不需要消息端点。</summary>
    public uint RegisterHostedWindow(string name, Action close, INativeIpcEndpoint? endpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(close);
        var id = Interlocked.Increment(ref _nextWindowId) - 1;
        if (!_windowNames.TryAdd(name, id)) throw new InvalidOperationException($"窗口名称重复：{name}");
        _hosted[id] = (name, close, endpoint is not null);
        try
        {
            if (endpoint is not null)
            {
                var ipc = _application?.NativeIpcTransport ?? throw new InvalidOperationException("原生 IPC 尚未就绪。");
                ipc.RegisterEndpoint(id, endpoint);
            }
            _application?.RegisterWindowReadiness(id, false, endpoint is null);
            return id;
        }
        catch
        {
            _hosted.TryRemove(id, out _);
            _windowNames.TryRemove(new KeyValuePair<string, uint>(name, id));
            throw;
        }
    }

    /// <summary>平台窗口已关闭时释放注册及其消息端点，不重复关闭原生窗口。</summary>
    public void UnregisterHostedWindow(uint id) => ReleaseHostedWindow(id, false);

    private bool ReleaseHostedWindow(uint id, bool close)
    {
        if (!_hosted.TryRemove(id, out var hosted)) return false;
        _windowNames.TryRemove(new KeyValuePair<string, uint>(hosted.Name, id));
        if (hosted.HasEndpoint)
        {
            _application?.NativeIpcTransport?.UnregisterWindow(id);
            Channels.ChannelManager.RemoveByWindow(id);
        }
        if (close) hosted.Close();
        return true;
    }

    /// <summary>
    /// 窗口创建事件，在新窗口创建后触发。
    /// 用于让外部组件（如日志桥接器）订阅新窗口的生命周期事件。
    /// </summary>
    public event Action<WebviewWindow>? WindowCreated;

    /// <summary>
    /// 注册窗口创建回调，在新窗口创建后触发。
    /// 对应 Wails v3 Go 版本 <c>WindowManager.OnCreate</c>。
    /// 内部委托给 <see cref="WindowCreated"/> 事件，返回的取消订阅函数可用于移除回调。
    /// </summary>
    /// <param name="callback">窗口创建回调，参数为新创建的窗口实例。</param>
    /// <returns>取消订阅函数，调用后移除该回调。</returns>
    public Action OnCreate(Action<WebviewWindow> callback)
    {
        WindowCreated += callback;
        return () => WindowCreated -= callback;
    }

    /// <summary>
    /// 创建新窗口，并注册窗口关闭事件监听器以自动清理窗口列表。
    /// </summary>
    /// <param name="options">窗口选项。</param>
    /// <returns>新创建窗口的 ID。</returns>
    public uint CreateWebviewWindow(WebviewWindowOptions options)
    {
        if (_platformApp is IHostedWindowPlatform)
            throw new NotSupportedException("请通过当前 UI 宿主的窗口管理器创建窗口。");
        var id = Interlocked.Increment(ref _nextWindowId) - 1;
        var window = new WebviewWindow(id, options.Name, options);

        _windows[id] = window;
        if (!string.IsNullOrEmpty(options.Name))
        {
            // 同名窗口会覆盖名称索引，导致按名称查找指向最新窗口；记录告警便于排查误用。
            if (_windowNames.TryGetValue(options.Name, out var existingId) && existingId != id)
            {
                _logger?.LogWarning(
                    "窗口名称重复：name={WindowName} 已被窗口 {ExistingId} 使用，名称索引将改指向窗口 {WindowId}",
                    options.Name, existingId, id);
            }

            _windowNames[options.Name] = id;
        }

        // P0-4：注册窗口级 CSP 到 AssetServer（通过 Application 静态引用）
        _application?.RegisterWindowCsp(options.Name, options.Csp);

        // 注册窗口关闭事件监听器，当窗口发出 WindowClosed 事件时自动从管理器中移除
        window.On((uint)WindowEventType.WindowClosed, () => ReleaseWindow(id, window));

        // 通知平台应用创建窗口，并回填平台实现，使 facade 全部方法可用（RH-WIN-01）。
        var impl = _platformApp?.CreateWebviewWindow(id, options);
        window.Impl = impl;

        // RH-WIN-02：原生 IPC 的窗口注册从平台层收敛到此，平台只需声明
        // SupportsNativeMessageChannel 能力，不再各自调用 NativeIpcTransport.RegisterWindow。
        if (impl is not null && _platformApp?.SupportsNativeMessageChannel == true)
        {
            _application?.NativeIpcTransport?.RegisterWindow(id, impl);
        }

        // P1-3-4：触发窗口创建事件，让外部组件可以订阅新窗口的控制台消息等
        _application?.RegisterWindowReadiness(id, impl is not null &&
            (_platformApp?.SupportsNativeMessageChannel != true || _application.NativeIpcTransport is null));
        WindowCreated?.Invoke(window);

        _logger?.LogDebug(
            "窗口已创建：id={WindowId} name={WindowName} 平台实现={HasImpl} 当前窗口数={WindowCount}",
            id, options.Name, impl is not null, _windows.Count);

        return id;
    }

    /// <summary>
    /// 根据 ID 获取窗口。
    /// </summary>
    /// <param name="id">窗口 ID。</param>
    /// <returns>匹配的窗口实例，若不存在则返回 null。</returns>
    public WebviewWindow? GetWindow(uint id)
    {
        return _windows.TryGetValue(id, out var window) ? window : null;
    }

    /// <summary>
    /// 根据名称获取窗口。
    /// </summary>
    /// <param name="name">窗口名称。</param>
    /// <returns>匹配的窗口实例，若不存在则返回 null。</returns>
    public WebviewWindow? GetWindowByName(string name)
    {
        if (_windowNames.TryGetValue(name, out var id))
        {
            return GetWindow(id);
        }
        return null;
    }

    /// <summary>
    /// 获取所有窗口。
    /// </summary>
    /// <returns>窗口只读列表。</returns>
    public IReadOnlyList<WebviewWindow> GetAllWindows()
    {
        return _windows.Values.ToList().AsReadOnly();
    }

    /// <summary>
    /// 获取当前活动窗口。
    /// 若平台应用支持获取当前窗口 ID，则返回对应窗口；否则返回 null。
    /// </summary>
    /// <returns>当前活动窗口，无则 null。</returns>
    public WebviewWindow? GetActiveWindow()
    {
        if (_platformApp is null)
        {
            return _windows.Values.FirstOrDefault();
        }

        var currentId = _platformApp.GetCurrentWindowId();
        return GetWindow(currentId);
    }

    /// <summary>
    /// 销毁窗口。
    /// </summary>
    /// <param name="id">窗口 ID。</param>
    public void DestroyWindow(uint id)
    {
        if (ReleaseHostedWindow(id, true)) return;
        if (_windows.TryGetValue(id, out var window))
        {
            ReleaseWindow(id, window);

            try
            {
                // DestroyWindow 是管理器的强制销毁入口；记录已先移除，不再让关闭钩子否决清理。
                window.ForceClose();
            }
            catch (Exception ex)
            {
                // 关闭窗口时的异常不应中断管理器操作
                _logger?.LogWarning(ex, "销毁窗口时关闭原生窗口失败：id={WindowId} name={WindowName}", id, window.Name);
            }
        }
    }

    /// <summary>
    /// 释放窗口记录（RH-WIN-02）：从注册表移除、反注册原生 IPC、通知平台清理缓存、清理窗口级 CSP。
    /// <para>
    /// 幂等：窗口正常关闭（<see cref="WindowEventType.WindowClosed"/>）与
    /// <see cref="DestroyWindow"/> 两条路径都会调用，重复调用直接返回。
    /// </para>
    /// </summary>
    /// <param name="id">窗口 ID。</param>
    /// <param name="window">窗口 facade 实例。</param>
    private void ReleaseWindow(uint id, WebviewWindow window)
    {
        if (!_windows.TryRemove(id, out _))
        {
            return;
        }

        if (!string.IsNullOrEmpty(window.Name))
        {
            _windowNames.TryRemove(window.Name, out _);

            // P0-4：清理窗口级 CSP 注册，避免内存泄漏
            _application?.AssetServer?.SetCspHeaderForWindow(window.Name, null);
        }

        // RH-WIN-02：原生 IPC 注销同样收敛到此，替代平台窗口 Close() 内的
        // Application.Get()?.NativeIpcTransport?.UnregisterWindow 静态调用。
        _application?.NativeIpcTransport?.UnregisterWindow(id);
        _application?.ReleaseWindowReadiness(id);

        // RH-WIN-02：通知平台清理自持的窗口缓存，避免对已销毁窗口继续执行原生操作。
        try
        {
            _platformApp?.OnWindowDestroyed(id);
        }
        catch (Exception ex)
        {
            // 平台缓存清理失败不应中断窗口移除流程
            _logger?.LogWarning(ex, "平台窗口缓存清理失败：id={WindowId}", id);
        }

        // RH-IPC-05：回收该窗口拥有的 Channel，防止前端未显式 channel:close 时泄漏。
        try
        {
            Channels.ChannelManager.RemoveByWindow(id);
        }
        catch (Exception ex)
        {
            // 通道清理失败不应中断窗口移除流程
            _logger?.LogWarning(ex, "窗口关联 Channel 清理失败：id={WindowId}", id);
        }

        _logger?.LogDebug("窗口已释放：id={WindowId} name={WindowName} 剩余窗口数={WindowCount}",
            id, window.Name, _windows.Count);
    }

    /// <summary>
    /// 清除所有窗口。
    /// </summary>
    public void Clear()
    {
        foreach (var id in _hosted.Keys) DestroyWindow(id);
        foreach (var id in _windows.Keys)
        {
            DestroyWindow(id);
        }
    }
}
