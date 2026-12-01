using NSubstitute;
using TUnit.Core;
using Wails.Net.Application.Windows;

namespace Wails.Net.Application.Tests;

/// <summary>
/// 无边框窗口标题栏双击行为解析与执行的单元测试（TUnit）。
/// 对应 Wails v3 Go 版本 <c>titlebar_doubleclick_action.go</c>（解析）与
/// <c>webview_window_titlebar_doubleclick.go</c>（执行）。
/// </summary>
[NotInParallel]
public sealed class TitlebarDoubleClickTests
{
    /// <summary>
    /// 偏好缺失（null / 空）或为 <c>Maximize</c> 时切换最大化。
    /// </summary>
    /// <param name="preference">偏好值（null 通过 <see cref="ParseNullPreference"/> 间接覆盖）。</param>
    [Test]
    [Arguments("")]
    [Arguments("Maximize")]
    public async Task Parse_MaximizeOrDefault_TogglesMaximise(string preference)
    {
        await Assert.That(TitlebarDoubleClickActionParser.Parse(preference))
            .IsEqualTo(TitlebarDoubleClickAction.ToggleMaximise);
    }

    /// <summary>
    /// 偏好缺失（null）时同样切换最大化。
    /// </summary>
    [Test]
    public async Task Parse_NullPreference_TogglesMaximise()
    {
        await Assert.That(TitlebarDoubleClickActionParser.Parse(ParseNullPreference()))
            .IsEqualTo(TitlebarDoubleClickAction.ToggleMaximise);
    }

    /// <summary>
    /// <c>Minimize</c> 偏好映射为最小化。
    /// </summary>
    [Test]
    public async Task Parse_Minimize_MapsToMinimise()
    {
        await Assert.That(TitlebarDoubleClickActionParser.Parse("Minimize"))
            .IsEqualTo(TitlebarDoubleClickAction.Minimise);
    }

    /// <summary>
    /// <c>None</c> 与未知取值映射为无操作（对应上游的 <c>default</c> 分支）。
    /// </summary>
    /// <param name="preference">偏好值。</param>
    [Test]
    [Arguments("None")]
    [Arguments("SomethingElse")]
    public async Task Parse_NoneOrUnknown_DoesNothing(string preference)
    {
        await Assert.That(TitlebarDoubleClickActionParser.Parse(preference))
            .IsEqualTo(TitlebarDoubleClickAction.None);
    }

    /// <summary>
    /// 全屏时不得切换最大化/最小化（对应上游的提前返回）。
    /// </summary>
    [Test]
    public async Task Apply_WhenFullscreen_DoesNothing()
    {
        var window = Substitute.For<IWebviewWindowImpl>();
        window.IsFullscreen().Returns(true);

        TitlebarDoubleClickHandler.Apply(window, TitlebarDoubleClickAction.ToggleMaximise);
        TitlebarDoubleClickHandler.Apply(window, TitlebarDoubleClickAction.Minimise);

        window.DidNotReceive().Maximise();
        window.DidNotReceive().UnMaximise();
        window.DidNotReceive().Minimise();
    }

    /// <summary>
    /// 未最大化时切换最大化。
    /// </summary>
    [Test]
    public async Task Apply_ToggleMaximise_WhenNotMaximised_Maximises()
    {
        var window = Substitute.For<IWebviewWindowImpl>();
        window.IsFullscreen().Returns(false);
        window.IsMaximised().Returns(false);

        TitlebarDoubleClickHandler.Apply(window, TitlebarDoubleClickAction.ToggleMaximise);

        window.Received(1).Maximise();
        window.DidNotReceive().UnMaximise();
    }

    /// <summary>
    /// 已最大化时还原。
    /// </summary>
    [Test]
    public async Task Apply_ToggleMaximise_WhenMaximised_Restores()
    {
        var window = Substitute.For<IWebviewWindowImpl>();
        window.IsFullscreen().Returns(false);
        window.IsMaximised().Returns(true);

        TitlebarDoubleClickHandler.Apply(window, TitlebarDoubleClickAction.ToggleMaximise);

        window.Received(1).UnMaximise();
        window.DidNotReceive().Maximise();
    }

    /// <summary>
    /// 最小化行为只调用 <see cref="IWebviewWindowImpl.Minimise"/>。
    /// </summary>
    [Test]
    public async Task Apply_Minimise_Minimises()
    {
        var window = Substitute.For<IWebviewWindowImpl>();
        window.IsFullscreen().Returns(false);

        TitlebarDoubleClickHandler.Apply(window, TitlebarDoubleClickAction.Minimise);

        window.Received(1).Minimise();
        window.DidNotReceive().Maximise();
    }

    /// <summary>
    /// 无操作行为不得触发任何窗口状态变化。
    /// </summary>
    [Test]
    public async Task Apply_None_DoesNothing()
    {
        var window = Substitute.For<IWebviewWindowImpl>();
        window.IsFullscreen().Returns(false);

        TitlebarDoubleClickHandler.Apply(window, TitlebarDoubleClickAction.None);

        window.DidNotReceive().Maximise();
        window.DidNotReceive().UnMaximise();
        window.DidNotReceive().Minimise();
    }

    /// <summary>
    /// 返回 null 偏好值（避免把 <c>null</c> 直接写进 <c>[Arguments]</c> 造成重载歧义）。
    /// </summary>
    /// <returns>null。</returns>
    private static string? ParseNullPreference() => null;
}
