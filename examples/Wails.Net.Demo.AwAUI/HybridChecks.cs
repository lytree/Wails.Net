using AwAUI;
using AwAUI.Platform;
using Microsoft.Extensions.DependencyInjection;
using Wails.Net.Application.AwAUI;
using App = Wails.Net.Application.Application;

namespace HybridDemo;

internal sealed class HybridChecks(bool smoke)
{
    private enum SmokeStage { Bridge, Resize, Freeze, Restore, MultiWindow, Passed }
    private SmokeStage _stage;
    private bool _failed;
    private AwWindow? _main;
    private AwWindowManager? _windows;
    internal bool Completed => !_failed && (!smoke || _stage == SmokeStage.Passed);

    internal void CheckNative(AwWindowManager windows, AwWindow window, App app)
    {
        _main = window;
        // The underlying AwAUI rectangles are logical and cannot be multiplied by an assumed global DPI.
        foreach (var screen in window.Window.Platform.Screens.All)
            Console.WriteLine($"[System] AW_SCREEN name={screen.Name} bounds={screen.Bounds} work={screen.WorkingArea} scale={screen.Scaling} primary={screen.IsPrimary}");
        var screens = app.GetScreens();
        var primary = app.GetPrimaryScreen();
        foreach (var screen in screens)
            Console.WriteLine($"[System] WAILS_SCREEN {screen} physical={screen.PhysicalBounds} work={screen.WorkArea} physicalWork={screen.PhysicalWorkArea}");
        var worker = Task.Run(app.GetScreens).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        if (screens.Length == 0 || primary == null || screens.Count(x => x.IsPrimary) != 1 ||
            screens.Select(x => x.Id).Distinct().Count() != screens.Length ||
            screens.Any(x => x.PhysicalWidth <= 0 || x.PhysicalHeight <= 0 || x.ScaleFactor <= 0 ||
                x.Width != x.Scale(x.PhysicalWidth,true) || x.Height != x.Scale(x.PhysicalHeight,true)) ||
            !screens.Select(x => (x.Id,x.PhysicalBounds,x.Bounds,x.ScaleFactor)).SequenceEqual(worker.Select(x => (x.Id,x.PhysicalBounds,x.Bounds,x.ScaleFactor))) ||
            primary.Id != screens.Single(x => x.IsPrimary).Id)
            throw new InvalidOperationException("屏幕/工作线程物理与逻辑坐标不一致");
#if WINDOWS
        var hwnd = window.Window.TryGetPlatformHandle()?.Handle ?? 0;
        var dpi = AwSystemServices.GetWindowDpi(hwnd);
        var current = screens.SingleOrDefault(x => x.Id == window.Window.CurrentScreen?.Name);
        if (hwnd == 0 || dpi == 0 || current == null || Math.Abs(current.ScaleFactor - dpi / 96f) > 0.01f)
            throw new InvalidOperationException("真实 HWND 的 DPI 和当前屏幕不一致");
        Console.WriteLine($"[System] HWND_DPI={dpi} current={current.Id}");
#endif
        var accent = app.GetAccentColor();
        var systemDark = app.IsDarkMode();
        if (accent.Length != 7 || accent[0] != '#' || !accent.Skip(1).All(Uri.IsHexDigit))
            throw new InvalidOperationException("强调色不是 RGB");
        app.SetThemeMode(Wails.Net.Application.Options.ThemeMode.Light);
        if (window.Window.Theme != WindowTheme.Light || app.IsDarkTheme) throw new InvalidOperationException("亮色模式未应用");
        var secondary = windows.OpenNative("system-theme-probe", new WindowOptions { Title = "Wails-QA-Theme", Size = new Size(220, 120) },
            _ => new AwAUI.UI.Div { Children = [new AwAUI.UI.Text("Synthetic theme QA")] });
        if (secondary.Window.Theme != WindowTheme.Light) throw new InvalidOperationException("新窗口未继承应用主题");
        app.SetThemeMode(Wails.Net.Application.Options.ThemeMode.Dark);
        if (window.Window.Theme != WindowTheme.Dark || secondary.Window.Theme != WindowTheme.Dark || !app.IsDarkTheme)
            throw new InvalidOperationException("暗色模式未同步到两个窗口");
        app.SetThemeMode(Wails.Net.Application.Options.ThemeMode.System);
        if (window.Window.Theme != WindowTheme.System || secondary.Window.Theme != WindowTheme.System || app.IsDarkTheme != systemDark)
            throw new InvalidOperationException("系统主题恢复错误");
        secondary.Window.Close();
        Console.WriteLine($"[System] PASS: native screen layout, worker same result, HWND={window.Window.TryGetPlatformHandle()?.Handle.ToInt64()}, app theme light/dark/system, dark={systemDark}, accent={accent}");
        Console.WriteLine($"[Hybrid] platform dialogs={window.Window.Platform.Dialogs.IsSupported} files={window.Window.Platform.Files.IsSupported} menu={window.Window.Platform.MenuBar.IsSupported}");
        if (window.Controller != null || windows.Count != 1 || app.NativeIpcTransport?.RegisteredWindowCount != 0)
            Fail("纯自绘窗口不应创建 IPC 端点");
        else
        {
            Console.WriteLine("[Hybrid] PASS: native only, no WebView endpoint");
            _stage = SmokeStage.Passed;
            Close();
        }
    }

    internal void CheckShutdown(AwWindowManager windows, AwWindow window, App app)
    {
        _main = window;
        _windows = windows;
        try
        {
            var platform = windows.Services.GetRequiredService<Wails.Net.Application.Platform.IPlatformApp>();
            using var started = new ManualResetEventSlim();
            var task = Task.Run(async () =>
            {
                started.Set();
                return await platform.ShowMessageDialog("Wails-QA-Shutdown", "Synthetic pending dialog", Wails.Net.Application.Dialogs.DialogStyle.Info, []);
            });
            if (!started.Wait(TimeSpan.FromSeconds(3))) throw new InvalidOperationException("dialog worker 未启动");
            Thread.Sleep(200); // intentionally hold the UI dispatcher until Destroy releases the pending caller
            if (task.IsCompleted) throw new InvalidOperationException("未形成等待中的 UI 对话框");
            Task.Run(platform.Destroy).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            var answer = task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (answer != -1) throw new InvalidOperationException($"关闭等待中的对话框应返回取消，而非 {answer}");
            Console.WriteLine("[System] PASS: shutdown cancels pending dialog caller while UI dispatcher is held");
            _stage = SmokeStage.Passed;
        }
        catch (Exception ex) { Fail(ex.Message); Close(); }
    }

    internal async Task CheckPlatformAsync(AwWindowManager windows, AwWindow window, App app)
    {
        _main = window;
        _windows = windows;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        Task OnUi(Action action)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            windows.Dispatch(() =>
            {
                try { action(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
            });
            return completion.Task.WaitAsync(deadline.Token);
        }
        try
        {
            var menu = new Wails.Net.Application.Menus.Menu();
            var section = menu.AddSubmenu("Wails-QA-Menu");
            var clicked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var checkbox = section.AddCheckboxMenuItem("Wails-QA-Check", false);
            checkbox.CallbackWithContext = ctx => clicked.TrySetResult(ctx.ClickedMenuItem == checkbox && ctx.IsChecked);
            section.AddMenuItem("Wails-QA-Disabled").IsDisabled = true;
            app.SetApplicationMenu(menu);
            var bar = window.Window.Platform.MenuBar;
            if (!bar.IsSupported || bar.Menu?.Items[0].Submenu?.Items.Count != 2)
                throw new InvalidOperationException("原生菜单未装配");
            Console.WriteLine($"[Platform] MENU_READY HWND={window.Window.TryGetPlatformHandle()?.Handle.ToInt64()} PID={Environment.ProcessId}");
            if (!await clicked.Task.WaitAsync(deadline.Token)) throw new InvalidOperationException("复选菜单回调上下文错误");
            await OnUi(() =>
            {
                if (!checkbox.Checked || bar.Menu?.Items[0].Submenu?.Items[0].IsChecked != true)
                    throw new InvalidOperationException("菜单选中状态未同步");
                section.Clear();
            });
            await Task.Delay(150, deadline.Token);
            await OnUi(() =>
            {
                if (bar.Menu?.Items[0].Submenu?.Items.Count != 0) throw new InvalidOperationException("菜单清空后未刷新");
                app.SetApplicationMenu(null);
                if (bar.Menu != null) throw new InvalidOperationException("菜单未移除");
            });
            Console.WriteLine("[Platform] PASS: native menu, checked callback, clear and remove");

            var dialogs = app.DialogManager ?? throw new InvalidOperationException("DialogManager unavailable");
            var callback = 0;
            Console.WriteLine("[Platform] MESSAGE_READY");
            var answer = await Task.Run(() => dialogs.ShowMessageDialog(new Wails.Net.Application.Dialogs.MessageDialogOptions
            {
                Title = "Wails-QA-Message", Message = "Synthetic test only",
                Style = Wails.Net.Application.Dialogs.DialogStyle.Question,
                Buttons =
                [
                    new() { Label = "OK", Callback = () => callback = 1 },
                    new() { Label = "Cancel", IsCancel = true, Callback = () => callback = 2 }
                ]
            })).WaitAsync(deadline.Token);
            if (answer != 0 || callback != 1) throw new InvalidOperationException($"消息确认结果 {answer}/{callback}");
            Console.WriteLine("[Platform] OPEN_READY");
            var selected = await Task.Run(() => dialogs.OpenFileDialog(new Wails.Net.Application.Dialogs.OpenFileDialogOptions
            {
                Title = "Wails-QA-Open", AllowFiles = true, Filters = ["Text|*.txt"]
            })).WaitAsync(deadline.Token);
            if (selected == null || Path.GetFileName(selected) != "Wails-QA-pick.txt") throw new InvalidOperationException($"文件选择结果 {selected}");
            Console.WriteLine("[Platform] MULTI_READY");
            var multiple = await Task.Run(() => dialogs.OpenMultipleFilesDialog(new Wails.Net.Application.Dialogs.OpenFileDialogOptions
            {
                Title = "Wails-QA-Multiple", AllowFiles = true, Filters = ["Text|*.txt"]
            })).WaitAsync(deadline.Token);
            if (multiple != null) throw new InvalidOperationException("取消多选应返回 null");
            Console.WriteLine("[Platform] SAVE_READY");
            var save = await Task.Run(() => dialogs.SaveFileDialog(new Wails.Net.Application.Dialogs.SaveFileDialogOptions
            {
                Title = "Wails-QA-Save", Filename = "Wails-QA-save.txt", Filters = ["Text|*.txt"]
            })).WaitAsync(deadline.Token);
            if (save != null) throw new InvalidOperationException("取消保存应返回 null");
            Console.WriteLine("[Platform] PASS: native modal and worker-thread file selection/cancellation");
            _stage = SmokeStage.Passed;
            Close();
        }
        catch (Exception ex) { Fail(ex.ToString()); }
    }

    internal async Task WatchAsync(AwWindowManager windows, AwWindow main, CancellationToken token)
    {
        _main = main;
        _windows = windows;
        if (!smoke) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(25), token).ConfigureAwait(false);
            windows.Dispatch(() => Fail($"冒烟测试超时，阶段 {_stage}"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal void CheckLayout(AwWindowManager windows, AwWindow main, App app, Action<bool> showModal, CancellationToken token)
    {
        Console.WriteLine("[Hybrid] PASS: AssetServer -> generated binding -> native event -> web ACK");
        if (!smoke || _stage != SmokeStage.Bridge) return;
        var window = main.Window;
        var controller = main.Controller!;
        var dispatcher = window.Host!.Dispatcher!;
        _stage = SmokeStage.Resize;
        int initialWidth = 0;

        async void Poll()
        {
            try
            {
                if (token.IsCancellationRequested) return;
                if (_stage == SmokeStage.Resize)
                {
                    var result = await controller.EvaluateScriptAsync("window.innerWidth", token);
                    if (!result.Succeeded || !int.TryParse(result.JsonResult, out var width) || width <= 0)
                        throw new InvalidOperationException($"WebView width: {result.JsonResult}");
                    if (initialWidth == 0)
                    {
                        initialWidth = width;
                        dispatcher.Post(() => window.Resize(new Size(800, 560)));
                    }
                    else if (width < initialWidth)
                    {
                        Console.WriteLine($"[Hybrid] PASS: viewport {initialWidth} -> {width}");
                        dispatcher.Post(() =>
                        {
                            _stage = SmokeStage.Freeze;
                            showModal(true);
                        });
                    }
                }
                else if (_stage == SmokeStage.Freeze && controller.IsAutoFrozenByOverlay)
                {
                    _stage = SmokeStage.Restore;
                    showModal(false);
                }
                else if (_stage == SmokeStage.Restore && !controller.IsAutoFrozenByOverlay)
                {
                    Console.WriteLine("[Hybrid] PASS: snapshot freeze and restore");
                    _stage = SmokeStage.MultiWindow;
                    CheckWindows(windows, app);
                    return;
                }
                await Task.Delay(80, token).ConfigureAwait(false);
                dispatcher.Post(Poll);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Fail($"{_stage}: {ex}"); }
        }

        dispatcher.Post(Poll);
    }

    internal void Fail(string error)
    {
        Console.Error.WriteLine($"[Hybrid] FAIL: {error}");
        _failed = true;
        if (smoke) Close();
    }


    private void CheckWindows(AwWindowManager windows, App app)
    {
        var native = Program.OpenSettings(windows, windows.Services.GetRequiredService<GreetingService>());
        var peer = windows.OpenMultiHybrid("peer", new WindowOptions
        {
            Title = "IPC peer · 同窗双网页", Size = new Size(760, 420)
        }, [new("peer"), new("peer-second")], w => new global::AwAUI.UI.Div
        {
            Style = "display:flex;flex-direction:row;width:100%;height:100%;",
            Children =
            [
                new AwAUI.WebView.WebView { Controller = w.Views[0].Controller, Source = w.Views[0].Source, Style = "flex:1;height:100%;" },
                new AwAUI.WebView.WebView { Controller = w.Views[1].Controller, Source = w.Views[1].Source, Style = "flex:1;height:100%;" }
            ]
        });
        if (windows.Count != 3 || app.NativeIpcTransport?.RegisteredWindowCount != 3 || native.Controller != null ||
            peer.Views.Count != 2 || peer.Views[0].Id == peer.Views[1].Id || peer.Views[0].Source.Host == peer.Views[1].Source.Host)
        {
            Fail("多窗口或同窗多端点注册错误");
            return;
        }
        try
        {
            windows.OpenMultiHybrid("rollback", new WindowOptions(), [new("rollback"), new("peer")], _ => new global::AwAUI.UI.Div());
            Fail("重复名称应拒绝");
            return;
        }
        catch (InvalidOperationException) { }
        try
        {
            windows.OpenMultiHybrid("unsafe", new WindowOptions(), [new("unsafe"), new("unsafe-second", "https://example.invalid/")], _ => new global::AwAUI.UI.Div());
            Fail("非本地入口应拒绝");
            return;
        }
        catch (ArgumentException) { }
        if (windows.Count != 3 || app.NativeIpcTransport?.RegisteredWindowCount != 3)
        {
            Fail("重复名称失败后未回滚");
            return;
        }

        var nonces = peer.Views.ToDictionary(v => v.Id, _ => Guid.NewGuid().ToString("N"));
        var received = new HashSet<uint>();
        var result = app.Events.On("hybrid.result", e =>
        {
            if (e.SenderWindowID is uint sender && nonces.TryGetValue(sender, out var nonce) && e.Data?.ToString() == "你好，WebView！")
                app.Events.EmitTo(sender, "hybrid.ping", nonce);
        });
        int ack = 0;
        ack = app.Events.On("hybrid.ack", e => windows.Dispatch(() =>
        {
            var value = e.Data?.ToString();
            if (!nonces.ContainsValue(value!)) return;
            if (e.SenderWindowID is not uint sender || !nonces.TryGetValue(sender, out var expected) || value != expected)
            {
                Fail("定向消息到达错误网页");
                return;
            }
            received.Add(sender);
            if (received.Count != 2) return;
            app.Events.Off(result);
            app.Events.Off(ack);
            peer.Window.Close();
            native.Window.Close();
            if (windows.Count != 1 || app.NativeIpcTransport?.RegisteredWindowCount != 1)
            {
                Fail("窗口关闭后未回收全部端点");
                return;
            }
            Console.WriteLine("[Hybrid] PASS: 3 native windows, 3 endpoints, 2 distinct same-window ACKs and rollback/close");
            _stage = SmokeStage.Passed;
            Close();
        }));
    }

    private void Close() => _main?.Window.Host?.Dispatcher?.Post(() =>
    {
        _windows?.Find("peer")?.Window.Close();
        _windows?.Find("settings")?.Window.Close();
        _main.Window.Close();
    });
}
