using Wails.Net.Application.Menus;
using Wails.Net.Application.SystemTray;

namespace Wails.Net.Application.Managers;

/// <summary>在桌面 UI 线程创建、更新和回收托盘，对应 Wails v3 systemtray.go。</summary>
public class DesktopSystemTrayManager : ISystemTrayManager, IDisposable
{
    private readonly Func<uint, ISystemTrayImpl> _create;
    private readonly Func<ISystemTrayImpl, bool> _visible;
    private readonly HashSet<ISystemTrayImpl> _trays = [];
    private int _nextId;
    private bool _disposed;

    /// <summary>由平台提供原生实例工厂和可见性查询。</summary>
    public DesktopSystemTrayManager(Func<uint, ISystemTrayImpl> create, Func<ISystemTrayImpl, bool> visible)
    {
        _create = create ?? throw new ArgumentNullException(nameof(create));
        _visible = visible ?? throw new ArgumentNullException(nameof(visible));
    }

    /// <inheritdoc />
    public ISystemTrayImpl CreateSystemTray(byte[] icon)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tray = _create((uint)Interlocked.Increment(ref _nextId));
        try
        {
            tray.SetIcon(icon);
            tray.Show();
            if (!_visible(tray)) throw new InvalidOperationException("无法显示系统托盘，请检查图标格式和桌面会话。");
            _trays.Add(tray);
            return tray;
        }
        catch
        {
            tray.Destroy();
            throw;
        }
    }

    /// <inheritdoc />
    public void DestroySystemTray(ISystemTrayImpl tray)
    {
        _trays.Remove(tray);
        tray.Destroy();
    }

    /// <inheritdoc />
    public void SetIcon(ISystemTrayImpl tray, byte[]? iconData)
    {
        if (iconData is not null) tray.SetIcon(iconData);
    }

    /// <inheritdoc />
    public void SetLabel(ISystemTrayImpl tray, string label) => tray.SetLabel(label);
    /// <inheritdoc />
    public void SetMenu(ISystemTrayImpl tray, Menu? menu) => tray.SetMenu(menu);
    /// <inheritdoc />
    public void SetTooltip(ISystemTrayImpl tray, string tooltip) => tray.SetTooltip(tooltip);
    /// <inheritdoc />
    public void Show(ISystemTrayImpl tray) => tray.Show();
    /// <inheritdoc />
    public void Hide(ISystemTrayImpl tray) => tray.Hide();
    /// <inheritdoc />
    public bool IsVisible(ISystemTrayImpl tray) => _visible(tray);

    /// <inheritdoc />
    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var tray in _trays.ToArray()) tray.Destroy();
        _trays.Clear();
        GC.SuppressFinalize(this);
    }
}
