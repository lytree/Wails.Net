using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Menus.Context;
using Wails.Net.Application.Platform;
using Wails.Net.Application.Windows;

namespace Wails.Net.Application.AwAUI;

internal sealed partial class AwPlatform
{
    private volatile Menu? _requestedMenu;
    private AwApplicationMenu? _menuBridge;

    public void SetApplicationMenu(Menu? menu)
    {
        _requestedMenu = menu;
        DispatchOnMainThread(ApplyMenu);
    }

    private void ApplyMenu()
    {
        if (_desktop is null) return;
        _menuBridge?.Destroy();
        _menuBridge = _requestedMenu is { } menu ? new AwApplicationMenu(menu, this, _desktop, services.GetRequiredService<ILogger<AwApplicationMenu>>()) : null;
        RefreshMenu();
    }

    private void RequestMenuQuit()
    {
        if (services.GetRequiredService<Application>().ShouldQuit()) Destroy();
    }

    private void ShowApplicationAbout() => services.GetRequiredService<Application>().ShowAboutDialog();

    private void RefreshMenu()
    {
        if (_desktop is null) return;
        if (_menuBridge is { } bridge) bridge.Refresh();
        else
            foreach (var window in _desktop.Windows)
                if (window.Host is not null && window.Platform.MenuBar.IsSupported)
                    window.Platform.MenuBar.Menu = null;
    }

    private sealed class AwApplicationMenu : IMenuImpl
    {
        private readonly Menu _menu;
        private readonly AwPlatform _owner;
        private readonly DesktopApplicationLifetime _desktop;
        private readonly ILogger _logger;
        private bool _destroyed;
        private int _refreshQueued;

        public AwApplicationMenu(Menu menu, AwPlatform owner, DesktopApplicationLifetime desktop, ILogger logger)
        {
            _menu = menu;
            _owner = owner;
            _desktop = desktop;
            _logger = logger;
            menu.AttachImpl(this);
            menu.UpdateDispatcher = owner.DispatchOnMainThread;
        }

        public void Refresh()
        {
            if (_destroyed) return;
            foreach (var window in _desktop.Windows.ToArray())
            {
                if (window.Host is null || window.IsClosed || !window.Platform.MenuBar.IsSupported) continue;
                window.Platform.MenuBar.Menu = Build(_menu, window);
            }
        }

        private NativeMenu Build(Menu menu, Window window)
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
                    Text = item.Label ?? MenuRoleHelper.GetDefaultLabel(item.Role) ?? string.Empty,
                    Gesture = item.Accelerator ?? MenuRoleHelper.GetDefaultAccelerator(item.Role),
                    IsEnabled = !item.IsDisabled && SupportsRole(item.Role, window),
                    IsChecked = item.IsCheckbox || item.IsRadio ? item.Checked : null
                };
                if (item.Items.Count > 0 || item.IsSubMenu) entry.Submenu = Build(item, window);
                else entry.Click += () => Click(item, window);
                native.Items.Add(entry);
            }
            return native;
        }

        private bool SupportsRole(MenuRole role, Window window) => role is MenuRole.None or MenuRole.Minimize or MenuRole.Maximize
            or MenuRole.CloseWindow or MenuRole.Zoom or MenuRole.Quit or MenuRole.About or MenuRole.Fullscreen
            or MenuRole.ToggleFullScreen || MenuRoleHelper.EditorCommand(role) is not null &&
                _owner._windows?.FindByWindow(window)?.Views.Count > 0;

        private async void Click(MenuItem item, Window window)
        {
            if (_destroyed || item.IsDisabled || !SupportsRole(item.Role, window)) return;
            try
            {
                if (MenuRoleHelper.EditorCommand(item.Role) is { } command)
                {
                    if (_owner._windows?.FindByWindow(window) is not { } host) return;
                    // 同一物理窗口的其他网页可能保留选区，只有焦点所在文档可执行编辑命令。
                    foreach (var view in host.Views)
                    {
                        if (_destroyed || window.IsClosed) return;
                        await view.Controller.EvaluateScriptAsync($"document.hasFocus() && document.execCommand('{command}')");
                    }
                    return;
                }
                switch (item.Role)
                {
                    case MenuRole.Minimize: window.Minimize(); return;
                    case MenuRole.Maximize:
                    case MenuRole.Zoom: window.ToggleMaximize(); return;
                    case MenuRole.ToggleFullScreen:
                    case MenuRole.Fullscreen: window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen; return;
                    case MenuRole.CloseWindow: window.Close(); return;
                    case MenuRole.Quit: _owner.RequestMenuQuit(); return;
                    case MenuRole.About:
                        _owner.ShowApplicationAbout();
                        return;
                }
                if (item.IsCheckbox) item.Checked = !item.Checked;
                var context = new MenuContext().WithClickedMenuItem(item).WithContextMenuData(item.ContextMenuData);
                context.WithChecked(item.Checked);
                if (item.CallbackWithContext is { } callback) callback(context);
                else item.Callback?.Invoke();
                Refresh();
            }
            catch (Exception ex) { _logger.LogError(ex, "执行 AwAUI 菜单项 {Item} 失败", item.ID); }
        }

        private void Update()
        {
            // Menu.Clear/Remove mutate the shared model around update notifications; rebuild after that operation completes.
            if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
            _owner._dispatcher?.Post(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                Refresh();
            });
        }
        public void Show() => Update();
        public void Hide() => _owner.DispatchOnMainThread(() =>
        {
            foreach (var window in _desktop.Windows.ToArray())
                if (window.Host is not null && window.Platform.MenuBar.IsSupported) window.Platform.MenuBar.Menu = null;
        });
        public void AddMenuItem(MenuItem item, int position) => Update();
        public void RemoveMenuItem(MenuItem item) => Update();
        public void UpdateMenuItem(MenuItem item) => Update();
        public void AddSubmenu(Menu submenu, int position) => Update();
        public void Destroy()
        {
            _destroyed = true;
            if (_menu.Impl == this)
            {
                _menu.Impl = null;
                _menu.UpdateDispatcher = null;
            }
        }
        public void SetLabel(string label) => Update();
        public void SetEnabled(bool enabled) => Update();
        public void SetChecked(bool @checked) => Update();
        public void SetAccelerator(string accelerator) => Update();
        public void SetBitmap(byte[]? bitmap) => Update();
        public void ApplyRole(MenuItem item, IWebviewWindowImpl? window) => Update();
    }
}
