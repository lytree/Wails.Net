#if !WINDOWS
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Threading;
using Wails.Net.Application.Managers;
using Wails.Net.Application.Menus;
using Wails.Net.Application.SystemTray;

namespace Wails.Net.Application.AwAUI;

/// <summary>基于 AwAUI 平台剪贴板服务的 Wails 剪贴板适配器：统一调度到平台 UI 线程执行后异步回传，调用方可在任意工作线程阻塞等待。</summary>
internal sealed class AwCrossPlatformClipboard(Func<PlatformServices> servicesProvider) : IClipboardManager
{
    global::AwAUI.Platform.Clipboard Service => servicesProvider().Clipboard;

    T InvokeUi<T>(Func<Task<T>> action)
    {
        var dispatcher = servicesProvider().Backend?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            return action().GetAwaiter().GetResult();

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            _ = CompleteAsync();
        });
        return tcs.Task.GetAwaiter().GetResult();

        async Task CompleteAsync()
        {
            try { tcs.SetResult(await action().ConfigureAwait(true)); }
            catch (Exception ex) { tcs.SetException(ex); }
        }
    }

    void InvokeUiVoid(Func<Task> action) => InvokeUi(async () => { await action().ConfigureAwait(false); return true; });

    public void SetText(string text) => InvokeUiVoid(() => Service.SetTextAsync(text ?? string.Empty));
    public string GetText() => InvokeUi(() => Service.GetTextAsync()) ?? string.Empty;
    public void SetHTML(string html, string fallbackText) =>
        InvokeUiVoid(async () =>
        {
            if (await Service.SetHtmlAsync(html ?? string.Empty).ConfigureAwait(false)) return;
            await Service.SetTextAsync(fallbackText ?? string.Empty).ConfigureAwait(false);
        });
    public string GetHTML() => InvokeUi(() => Service.GetHtmlAsync()) ?? string.Empty;

    public void SetImage(byte[] imageData)
    {
        if (imageData is not { Length: > 0 }) return;
        InvokeUiVoid(async () =>
        {
            using var bitmap = ImageDecoder.Decode(imageData);
            await Service.SetImageAsync(bitmap).ConfigureAwait(false);
        });
    }

    public byte[]? GetImage() => InvokeUi(async () =>
    {
        using var bitmap = await Service.GetImageAsync().ConfigureAwait(false);
        return bitmap is null ? null : PngCodec.Encode(bitmap);
    });

    public void Clear() => InvokeUiVoid(() => Service.ClearAsync());
}

internal sealed class AwCrossPlatformTrayManager(Func<PlatformServices> servicesProvider, IDispatcher dispatcher) : ISystemTrayManager, IDisposable
{
    private readonly List<AwCrossPlatformTray> _trays = [];
    private readonly object _gate = new();

    public ISystemTrayImpl CreateSystemTray(byte[] icon)
    {
        var impl = new AwCrossPlatformTray(servicesProvider, dispatcher);
        lock (_gate) _trays.Add(impl);
        impl.SetIcon(icon);
        return impl;
    }

    public void Dispose()
    {
        AwCrossPlatformTray[] snapshot;
        lock (_gate) { snapshot = _trays.ToArray(); _trays.Clear(); }
        foreach (var tray in snapshot) tray.Destroy();
    }

    public void DestroySystemTray(ISystemTrayImpl tray)
    {
        tray.Destroy();
        if (tray is AwCrossPlatformTray item) lock (_gate) _trays.Remove(item);
    }
    public void SetIcon(ISystemTrayImpl tray, byte[]? iconData) { if (iconData is { Length: > 0 }) tray.SetIcon(iconData); }
    public void SetLabel(ISystemTrayImpl tray, string label) => tray.SetLabel(label);
    public void SetMenu(ISystemTrayImpl tray, Menu? menu) => tray.SetMenu(menu);
    public void SetTooltip(ISystemTrayImpl tray, string tooltip) => tray.SetTooltip(tooltip);
    public void Show(ISystemTrayImpl tray) => tray.Show();
    public void Hide(ISystemTrayImpl tray) => tray.Hide();
    public bool IsVisible(ISystemTrayImpl tray) => tray is AwCrossPlatformTray t && t.Visible;
}

internal sealed class AwCrossPlatformTray : ISystemTrayImpl
{
    private readonly TrayIcon _icon;
    private readonly IDispatcher _dispatcher;
    private Bitmap? _image;
    private bool _disposed;
    private Menu? _menu;

    internal bool Visible => !_disposed && _icon.IsVisible;

    public event Action? OnTrayClick;
    public event Action? OnTrayRightClick;
    public event Action? OnTrayDoubleClick;
    // 平台托盘后端暂不提供的交互事件通过自定义访问器避免编译器 CS0067 空事件告警，订阅方仍可按契约注册。
    private Action? _rightDouble, _mouseEnter, _mouseLeave;
    public event Action? OnTrayRightDoubleClick { add => _rightDouble += value; remove => _rightDouble -= value; }
    public event Action? OnTrayMouseEnter { add => _mouseEnter += value; remove => _mouseEnter -= value; }
    public event Action? OnTrayMouseLeave { add => _mouseLeave += value; remove => _mouseLeave -= value; }

    public AwCrossPlatformTray(Func<PlatformServices> servicesProvider, IDispatcher dispatcher)
    {
        _icon = servicesProvider().Tray.Create();
        _dispatcher = dispatcher;
        _icon.Clicked += () => OnTrayClick?.Invoke();
        _icon.DoubleClicked += () => OnTrayDoubleClick?.Invoke();
        _icon.ContextRequested += () => OnTrayRightClick?.Invoke();
    }

    public void SetIcon(byte[] iconData)
    {
        if (_disposed || iconData is not { Length: > 0 }) return;
        _icon.IsTemplateIcon = false;
        ReplaceImage(iconData);
    }

    public void SetDarkModeIcon(byte[] iconData) => SetIcon(iconData);
    public void SetTemplateIcon(byte[] iconData)
    {
        if (_disposed || iconData is not { Length: > 0 }) return;
        _icon.IsTemplateIcon = true;
        ReplaceImage(iconData);
    }

    private void ReplaceImage(byte[] data)
    {
        var next = ImageDecoder.Decode(data);
        OnUi(() =>
        {
            if (_disposed) { next.Dispose(); return; }
            var old = _image;
            _image = next;
            _icon.Icon = next;
            old?.Dispose();
        });
    }

    public void SetLabel(string label) => OnUi(() => _icon.Title = label);
    public void SetTooltip(string tooltip) => OnUi(() => _icon.ToolTip = tooltip);

    public void SetMenu(Menu? menu)
    {
        _menu = menu;
        OnUi(() => _icon.Menu = menu is null ? null : BuildMenu(menu));
    }

    public void Show() => OnUi(() => _icon.IsVisible = true);
    public void Hide() => OnUi(() => _icon.IsVisible = false);

    public void Destroy()
    {
        if (_disposed) return;
        _disposed = true;
        OnUi(() =>
        {
            _icon.Dispose();
            _image?.Dispose();
            _image = null;
        });
    }

    private void OnUi(Action action)
    {
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.Post(action);
    }

    private NativeMenu BuildMenu(Menu menu)
    {
        var native = new NativeMenu();
        foreach (var item in menu.Items)
        {
            if (item.IsSeparator || item.Role == MenuRole.Separator)
            {
                native.Items.Add(NativeMenuItem.Separator());
                continue;
            }
            var entry = new NativeMenuItem
            {
                Text = item.Label ?? string.Empty,
                IsEnabled = !item.IsDisabled,
                IsChecked = item.IsCheckbox || item.IsRadio ? item.Checked : null
            };
            if (item.Items.Count > 0 || item.IsSubMenu) entry.Submenu = BuildMenu(item);
            else
            {
                var captured = item;
                entry.Click += () =>
                {
                    if (captured.IsCheckbox) captured.Checked = !captured.Checked;
                    captured.Callback?.Invoke();
                    OnUi(() => _icon.Menu = _menu is null ? null : BuildMenu(_menu));
                };
            }
            native.Items.Add(entry);
        }
        return native;
    }
}
#endif
