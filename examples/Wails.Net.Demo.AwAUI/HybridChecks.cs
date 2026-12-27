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
        if (window.Controller != null || windows.Count != 1 || app.NativeIpcTransport?.RegisteredWindowCount != 0)
            Fail("纯自绘窗口不应创建 IPC 端点");
        else
        {
            Console.WriteLine("[Hybrid] PASS: native only, no WebView endpoint");
            _stage = SmokeStage.Passed;
            Close();
        }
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
        var peer = windows.OpenHybrid("peer", new WindowOptions
        {
            Title = "IPC peer", Size = new Size(520, 420)
        }, w => new AwAUI.WebView.WebView { Controller = w.Controller, Source = w.Source, Style = "width:100%;height:100%;" });
        if (windows.Count != 3 || app.NativeIpcTransport?.RegisteredWindowCount != 2 || native.Controller != null)
        {
            Fail("多窗口注册错误");
            return;
        }

        var nonce = Guid.NewGuid().ToString("N");
        var result = app.Events.On("hybrid.result", e =>
        {
            if (e.SenderWindowID == peer.Id && e.Data?.ToString() == "你好，WebView！")
                app.Events.EmitTo(peer.Id, "hybrid.ping", nonce);
        });
        int ack = 0;
        ack = app.Events.On("hybrid.ack", e => windows.Dispatch(() =>
        {
            if (e.Data?.ToString() != nonce) return;
            if (e.SenderWindowID != peer.Id) { Fail("定向消息到达错误窗口"); return; }
            app.Events.Off(result);
            app.Events.Off(ack);
            peer.Window.Close();
            native.Window.Close();
            if (windows.Count != 1 || app.NativeIpcTransport?.RegisteredWindowCount != 1)
            {
                Fail("窗口关闭后未回收端点");
                return;
            }
            Console.WriteLine("[Hybrid] PASS: 3 windows, 2 endpoints, directed ACK and independent close");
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
