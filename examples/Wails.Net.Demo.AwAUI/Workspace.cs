using AwAUI.UI;
using Wails.Net.Application.AwAUI;
using Button = AwAUI.Controls.Button;
using App = Wails.Net.Application.Application;

namespace HybridDemo;

internal sealed partial class Workspace(AwWindowManager windows, AwWindow window, App app, GreetingService service, HybridChecks checks) : Component
{
    private readonly State<string> _status = new("正在加载本地网页…");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<int> _listeners = [];
    private string? _pending;
    private readonly State<bool> _modal = new(false);
    private bool _bindingVerified;

    protected override void OnMount()
    {
        _listeners.Add(app.Events.On("hybrid.result", e => windows.Dispatch(() =>
        {
            if (e.SenderWindowID != window.Id) return;
            var value = e.Data?.ToString();
            _status.Value = $"网页返回   {value}";
            if (value == service.Greet("WebView"))
            {
                _bindingVerified = true;
                Send();
            }
        })));
        _listeners.Add(app.Events.On("hybrid.ack", e => windows.Dispatch(() =>
        {
            if (e.SenderWindowID != window.Id || _pending is null || e.Data?.ToString() != _pending) return;
            _pending = null;
            _status.Value = "双向通信已验证";
            if (_bindingVerified) checks.CheckLayout(windows, window, app, open => _modal.Value = open, _lifetime.Token);
        })));
        _listeners.Add(app.Events.On("hybrid.error", e => windows.Dispatch(() => checks.Fail(e.Data?.ToString() ?? "网页异常"))));
        _ = checks.WatchAsync(windows, window, _lifetime.Token);
    }

    private void Send()
    {
        _pending = Guid.NewGuid().ToString("N");
        app.Events.EmitTo(window.Id, "hybrid.ping", _pending);
    }

    protected override void OnUnmount()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        foreach (var id in _listeners) app.Events.Off(id);
    }

    protected override Node Build()
    {
        var children = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:16px;padding:20px 26px;",
                Children =
                [
                    new Text("Wails.Net   /   AwAUI") { Style = "font-size:20px;font-weight:700;flex:1;" },
                    new Button { OnClick = _ => _status.Value = service.Greet("AwAUI"), Children = [new Text("调用本地服务")] },
                    new Button { OnClick = _ => _modal.Value = true, Children = [new Text("自绘弹窗")] },
                    new Button { OnClick = _ => Program.OpenSettings(windows, service), Children = [new Text("自绘窗口")] },
                    new Button { IsAccent = true, OnClick = _ => Send(), Children = [new Text("发送到网页")] }
                ]
            },
            new AwAUI.WebView.WebView
            {
                Controller = window.Controller, Source = window.Source,
                Style = "flex:1;min-height:160px;margin:0 24px;border-radius:14px;overflow:hidden;"
            },
            new Text("AwAUI   ·   " + _status.Value) { Style = "padding:16px 26px;font-size:14px;color:#236558;" }
        };
        if (_modal.Value)
        {
            children.Add(new Portal
            {
                Children =
                [
                    new Div
                    {
                        Style = "position:fixed;left:0;top:0;right:0;bottom:0;background-color:rgba(8,28,25,0.6);display:flex;align-items:center;justify-content:center;",
                        Children =
                        [
                            new Div
                            {
                                Style = "width:340px;background-color:white;border-radius:16px;padding:24px;display:flex;flex-direction:column;gap:16px;",
                                Children =
                                [
                                    new Text("AwAUI 自绘弹窗") { Style = "font-size:20px;font-weight:700;" },
                                    new Text("下方网页暂时显示为快照。关闭后可继续操作网页。"),
                                    new Button { IsAccent = true, OnClick = _ => _modal.Value = false, Children = [new Text("返回网页")] }
                                ]
                            }
                        ]
                    }
                ]
            });
        }
        return new Div
        {
            Style = "display:flex;flex-direction:column;width:100%;height:100%;background-color:#f2f5f4;color:#173632;",
            Children = children
        };
    }
}
