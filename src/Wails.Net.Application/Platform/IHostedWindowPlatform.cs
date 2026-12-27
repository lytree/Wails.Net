namespace Wails.Net.Application.Platform;

/// <summary>由 UI 宿主负责初始窗口及主循环的可选平台，扩展 Wails v3 application.go 的启动过程。</summary>
public interface IHostedWindowPlatform : IPlatformApp
{
    /// <summary>在 UI 调度器和初始窗口可用后通知宿主就绪，直到主循环退出才返回。</summary>
    int Run(Action ready);
}
