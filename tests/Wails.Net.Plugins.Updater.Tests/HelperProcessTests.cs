using TUnit.Core;
using Wails.Net.Plugins.Updater.Services;

namespace Wails.Net.Plugins.Updater.Tests;

/// <summary>覆盖启动确认与退出、超时同时到达的边界，不创建真实子进程。</summary>
[NotInParallel]
public sealed class HelperProcessTests
{
    [Test]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(false, false)]
    public async Task WaitForStartup_FinalPoll_PrefersConfirmation(bool exited, bool confirmed)
    {
        var checkedExit = false;
        var result = HelperProcess.WaitForStartup(() => checkedExit && confirmed, () =>
        {
            checkedExit = true;
            return exited;
        }, () => true);

        var expected = confirmed ? HelperProcess.StartupResult.Confirmed
            : exited ? HelperProcess.StartupResult.Exited : HelperProcess.StartupResult.TimedOut;
        await Assert.That(result).IsEqualTo(expected);
    }
}
