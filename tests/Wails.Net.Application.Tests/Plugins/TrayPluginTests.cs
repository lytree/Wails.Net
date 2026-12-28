using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TUnit.Core;
using Wails.Net.Application.Commands;
using Wails.Net.Application.Managers;
using Wails.Net.Application.Options;
using Wails.Net.Application.Platform;
using Wails.Net.Application.Plugins;
using Wails.Net.Application.SystemTray;
using Wails.Net.Plugins.Tray;

namespace Wails.Net.Application.Tests.Plugins;

[NotInParallel]
public sealed class TrayPluginTests
{
    [Test]
    public async Task Commands_DispatchToPlatform_ManageOneTray()
    {
        var app = new Application(new ApplicationOptions());
        var platform = Substitute.For<IPlatformApp>();
        var manager = Substitute.For<ISystemTrayManager>();
        var tray = Substitute.For<ISystemTrayImpl>();
        manager.CreateSystemTray(Arg.Any<byte[]>()).Returns(tray);
        manager.IsVisible(tray).Returns(true);
        platform.SystemTrayManager.Returns(manager);
        platform.When(p => p.DispatchOnMainThread(Arg.Any<Action>())).Do(c => c.Arg<Action>()());
        app.SetPlatformApp(platform);
        var plugin = new TrayPlugin();
        var services = new ServiceCollection().AddSingleton(app);
        plugin.ConfigureServices(services);
        using var provider = services.BuildServiceProvider();
        var ctx = Substitute.For<ICommandContext>();
        ctx.Services.Returns(provider);
        var context = Substitute.For<IPluginContext>();
        var commands = new CommandRegistry();
        context.Commands.Returns(commands);
        plugin.Configure(context);
        var icon = new TrayIconOptions { IconData = [1, 2] };
        object? Call(string name, params object[] args) => CommandTestHelper.Invoke(commands, "tray." + name, [ctx, .. args]);
        await Assert.That(() => Call("create", new TrayIconOptions())).ThrowsExactly<ArgumentException>();
        Call("create", icon);
        await Assert.That(() => Call("create", icon)).ThrowsExactly<InvalidOperationException>();
        Call("hide");
        Call("show");
        Call("setTooltip", new TrayTooltipOptions { Tooltip = "demo" });
        await Assert.That((bool)Call("isVisible")!).IsTrue();
        Call("destroy");
        await Assert.That(() => Call("show")).ThrowsExactly<InvalidOperationException>();
        manager.Received(1).CreateSystemTray(Arg.Any<byte[]>());
        manager.Received(1).Hide(tray);
        manager.Received(1).Show(tray);
        manager.Received(1).SetTooltip(tray, "demo");
        manager.Received(1).DestroySystemTray(tray);
        platform.Received().DispatchOnMainThread(Arg.Any<Action>());
    }
}
