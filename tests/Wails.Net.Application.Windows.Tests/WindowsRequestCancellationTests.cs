using System.Text.Json;
using TUnit.Core;
using Wails.Net.Application.Platform;

namespace Wails.Net.Application.Windows.Tests;

/// <summary>
/// <see cref="WindowsRequestCancellation"/> 中纯逻辑部分的单元测试（TUnit）。
/// 对应 Wails v3 Go 版本 <c>pkg/application/request_cancellation_windows.go</c>：
/// 会话命令序列、keepalive fragment 解析、<c>Runtime.bindingCalled</c> 载荷状态机。
/// 依赖 WebView2 运行时的行为不在此处覆盖（见 FIX-03 的 GUI 手测项）。
/// </summary>
public sealed class WindowsRequestCancellationTests
{
    /// <summary>keepalive 身份样例（36 位 UUID）。</summary>
    private const string KeepaliveId = "6f1a9c4e-2b7d-4c8a-9f3e-5d0b7a1c2e3f";

    /// <summary>
    /// 根会话命令必须按「Network → Runtime → 绑定 → Page → 预置脚本 → Fetch → 自动附加」顺序下发，
    /// 且 <c>Fetch.enable</c> 必须先于 <c>Target.setAutoAttach</c>（否则首批 worker 拦截不生效）。
    /// </summary>
    [Test]
    public async Task BuildSessionCommands_RootSession_FollowsUpstreamOrder()
    {
        var commands = WindowsRequestCancellation.BuildSessionCommands(string.Empty);

        var methods = commands.Select(command => command.Method).ToList();

        await AssertSequence(methods, [
            "Network.enable",
            "Runtime.enable",
            "Runtime.addBinding",
            "Page.enable",
            "Page.addScriptToEvaluateOnNewDocument",
            "Fetch.enable",
            "Target.setAutoAttach"
        ]);

        await Assert.That(commands.Count(command => command.CaptureScriptId)).IsEqualTo(1);
        await Assert.That(methods.IndexOf("Fetch.enable")).IsLessThan(methods.IndexOf("Target.setAutoAttach"));
    }

    /// <summary>
    /// worker 子会话不下发 Page/Fetch，改为评估两个脚本，且嵌套 Worker 转发为 best-effort。
    /// </summary>
    [Test]
    public async Task BuildSessionCommands_WorkerSession_EvaluatesScriptsAndToleratesFailure()
    {
        var commands = WindowsRequestCancellation.BuildSessionCommands("session-1");

        var methods = commands.Select(command => command.Method).ToList();

        await AssertSequence(methods, [
            "Network.enable",
            "Runtime.enable",
            "Runtime.addBinding",
            "Runtime.evaluate",
            "Runtime.evaluate",
            "Target.setAutoAttach"
        ]);

        var evaluations = commands.Where(command => command.Method == "Runtime.evaluate").ToList();
        await Assert.That(evaluations.Count).IsEqualTo(2);

        // 第一个（keepalive）失败必须中止配置，第二个（嵌套 Worker 转发）只记录日志。
        await Assert.That(evaluations[0].Optional).IsFalse();
        await Assert.That(evaluations[1].Optional).IsTrue();

        // 子会话不得再次启用 Fetch/Page（worker 请求由根会话拦截）。
        await Assert.That(methods.Contains("Fetch.enable")).IsFalse();
        await Assert.That(methods.Contains("Page.enable")).IsFalse();
    }

    /// <summary>
    /// 命令参数必须是合法 JSON 对象（错误格式会被 WebView2 直接拒绝）。
    /// </summary>
    [Test]
    public async Task BuildSessionCommands_AllParametersAreValidJson()
    {
        foreach (var session in new[] { string.Empty, "session-1" })
        {
            foreach (var command in WindowsRequestCancellation.BuildSessionCommands(session))
            {
                using var document = JsonDocument.Parse(command.Parameters);
                await Assert.That(document.RootElement.ValueKind).IsEqualTo(JsonValueKind.Object);
            }
        }
    }

    /// <summary>
    /// keepalive 标记可能位于 fragment 中任意位置，必须取最后一个标记之后的内容。
    /// </summary>
    [Test]
    public async Task ParseKeepaliveId_LastMarkerWins()
    {
        await Assert.That(WindowsRequestCancellation.ParseKeepaliveId(null)).IsNull();
        await Assert.That(WindowsRequestCancellation.ParseKeepaliveId(string.Empty)).IsNull();
        await Assert.That(WindowsRequestCancellation.ParseKeepaliveId("section")).IsNull();
        await Assert.That(WindowsRequestCancellation.ParseKeepaliveId("&__wails_keepalive=")).IsNull();

        var single = WindowsRequestCancellation.ParseKeepaliveId("&__wails_keepalive=" + KeepaliveId);
        await Assert.That(single).IsEqualTo(KeepaliveId);

        var nested = WindowsRequestCancellation.ParseKeepaliveId(
            "&__wails_keepalive=stale&__wails_keepalive=" + KeepaliveId);
        await Assert.That(nested).IsEqualTo(KeepaliveId);
    }

    /// <summary>
    /// <c>bindingCalled</c> 必须只接受本机制的绑定名，且身份长度必须为 36。
    /// </summary>
    [Test]
    public async Task ParseKeepalivePayload_ValidatesBindingAndIdentity()
    {
        var valid = WindowsRequestCancellation.ParseKeepalivePayload(
            BuildBindingEvent("__wailsAssetKeepalive", KeepaliveId, "start", 7));
        await Assert.That(valid.Kind).IsEqualTo(WindowsRequestCancellation.KeepaliveEventParseKind.Valid);
        await Assert.That(valid.Id).IsEqualTo(KeepaliveId);
        await Assert.That(valid.State).IsEqualTo(WindowsRequestCancellation.KeepaliveState.Start);
        await Assert.That(valid.ContextId).IsEqualTo(7);

        var otherBinding = WindowsRequestCancellation.ParseKeepalivePayload(
            BuildBindingEvent("someOtherBinding", KeepaliveId, "start", 7));
        await Assert.That(otherBinding.Kind).IsEqualTo(WindowsRequestCancellation.KeepaliveEventParseKind.Ignored);

        var shortId = WindowsRequestCancellation.ParseKeepalivePayload(
            BuildBindingEvent("__wailsAssetKeepalive", "too-short", "start", 7));
        await Assert.That(shortId.Kind).IsEqualTo(WindowsRequestCancellation.KeepaliveEventParseKind.Invalid);

        var badState = WindowsRequestCancellation.ParseKeepalivePayload(
            BuildBindingEvent("__wailsAssetKeepalive", KeepaliveId, "unknown", 7));
        await Assert.That(badState.Kind).IsEqualTo(WindowsRequestCancellation.KeepaliveEventParseKind.Invalid);

        var malformed = WindowsRequestCancellation.ParseKeepalivePayload("{not json");
        await Assert.That(malformed.Kind).IsEqualTo(WindowsRequestCancellation.KeepaliveEventParseKind.Invalid);
    }

    /// <summary>
    /// 状态机：start/end/abort/failed 必须映射到对应分支，未知状态不得被当作有效值。
    /// </summary>
    /// <param name="text">状态字符串。</param>
    /// <param name="expected">期望的状态名（<see cref="WindowsRequestCancellation.KeepaliveState"/> 的成员名）。</param>
    [Test]
    [Arguments("start", "Start")]
    [Arguments("end", "End")]
    [Arguments("abort", "Abort")]
    [Arguments("failed", "Failed")]
    public async Task ParseKeepalivePayload_MapsStates(string text, string expected)
    {
        var result = WindowsRequestCancellation.ParseKeepalivePayload(
            BuildBindingEvent("__wailsAssetKeepalive", KeepaliveId, text, 1));

        await Assert.That(result.Kind).IsEqualTo(WindowsRequestCancellation.KeepaliveEventParseKind.Valid);
        await Assert.That(result.State.ToString()).IsEqualTo(expected);
    }

    /// <summary>
    /// 构造 CDP <c>Runtime.bindingCalled</c> 事件参数（与 WebView2 实际载荷形状一致）。
    /// </summary>
    /// <param name="name">绑定名。</param>
    /// <param name="id">keepalive 身份。</param>
    /// <param name="state">状态字符串。</param>
    /// <param name="contextId">执行上下文标识。</param>
    /// <returns>事件参数 JSON。</returns>
    private static string BuildBindingEvent(string name, string id, string state, long contextId) =>
        JsonSerializer.Serialize(new
        {
            name,
            payload = JsonSerializer.Serialize(new { ID = id, State = state }),
            executionContextId = contextId
        });

    /// <summary>
    /// 断言方法名列表与期望顺序完全一致。
    /// </summary>
    /// <param name="actual">实际方法名列表。</param>
    /// <param name="expected">期望方法名列表。</param>
    /// <returns>断言任务。</returns>
    private static async Task AssertSequence(IReadOnlyList<string> actual, string[] expected)
    {
        await Assert.That(actual.Count).IsEqualTo(expected.Length);

        for (var index = 0; index < expected.Length; index++)
        {
            await Assert.That(actual[index]).IsEqualTo(expected[index]);
        }
    }
}
