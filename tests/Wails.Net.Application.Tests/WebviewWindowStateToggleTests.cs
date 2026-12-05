using TUnit.Core;
using Wails.Net.Application.Logging;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Options;
using Wails.Net.Application.Screens;
using Wails.Net.Application.Windows;
using Wails.Net.Events;

namespace Wails.Net.Application.Tests;

/// <summary>
/// WebviewWindow 状态切换方法的单元测试（TUnit）。
/// 对应项 6：ToggleFullscreen/ToggleMaximise/ToggleFrameless/ForceReload/Flash。
/// </summary>
[NotInParallel]
public sealed class WebviewWindowStateToggleTests
{
    /// <summary>
    /// 创建带记录型桩实现的 WebviewWindow 实例。
    /// </summary>
    private static (WebviewWindow window, RecordingWebviewWindowStub stub) CreateWindow(bool frameless = false)
    {
        var stub = new RecordingWebviewWindowStub();
        var window = new WebviewWindow(1, "Test", new WebviewWindowOptions { Name = "Test", Frameless = frameless })
        {
            Impl = stub
        };
        return (window, stub);
    }

    [Test]
    public async Task ToggleFullscreen_WhenNotFullscreen_CallsFullscreen()
    {
        // 安排
        var (window, stub) = CreateWindow();
        stub.FullscreenReturnValue = false;

        // 操作
        window.ToggleFullscreen();

        // 断言
        await Assert.That(stub.FullscreenCallCount).IsEqualTo(1);
        await Assert.That(stub.UnFullscreenCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task ToggleFullscreen_WhenFullscreen_CallsUnFullscreen()
    {
        // 安排
        var (window, stub) = CreateWindow();
        stub.FullscreenReturnValue = true;

        // 操作
        window.ToggleFullscreen();

        // 断言
        await Assert.That(stub.FullscreenCallCount).IsEqualTo(0);
        await Assert.That(stub.UnFullscreenCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task ToggleMaximise_WhenNotMaximised_CallsMaximise()
    {
        // 安排
        var (window, stub) = CreateWindow();
        stub.MaximisedReturnValue = false;

        // 操作
        window.ToggleMaximise();

        // 断言
        await Assert.That(stub.MaximiseCallCount).IsEqualTo(1);
        await Assert.That(stub.UnMaximiseCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task ToggleMaximise_WhenMaximised_CallsUnMaximise()
    {
        // 安排
        var (window, stub) = CreateWindow();
        stub.MaximisedReturnValue = true;

        // 操作
        window.ToggleMaximise();

        // 断言
        await Assert.That(stub.MaximiseCallCount).IsEqualTo(0);
        await Assert.That(stub.UnMaximiseCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task ToggleFrameless_WhenFramed_CallsSetFramelessTrue()
    {
        // 安排 - 初始为有边框（Frameless=false）
        var (window, stub) = CreateWindow(frameless: false);

        // 操作
        window.ToggleFrameless();

        // 断言
        await Assert.That(stub.SetFramelessCallCount).IsEqualTo(1);
        await Assert.That(stub.LastFramelessValue).IsTrue();
        await Assert.That(window.Options.Frameless).IsTrue();
    }

    [Test]
    public async Task ToggleFrameless_WhenFrameless_CallsSetFramelessFalse()
    {
        // 安排 - 初始为无边框（Frameless=true）
        var (window, stub) = CreateWindow(frameless: true);

        // 操作
        window.ToggleFrameless();

        // 断言
        await Assert.That(stub.SetFramelessCallCount).IsEqualTo(1);
        await Assert.That(stub.LastFramelessValue).IsFalse();
        await Assert.That(window.Options.Frameless).IsFalse();
    }

    [Test]
    public async Task ToggleFrameless_CalledTwice_ReturnsToOriginalState()
    {
        // 安排
        var (window, stub) = CreateWindow(frameless: false);

        // 操作 - 切换两次
        window.ToggleFrameless();
        window.ToggleFrameless();

        // 断言 - 回到原始状态
        await Assert.That(stub.SetFramelessCallCount).IsEqualTo(2);
        await Assert.That(window.Options.Frameless).IsFalse();
    }

    [Test]
    public async Task SetFrameless_UpdatesOptionsFrameless()
    {
        // 安排
        var (window, stub) = CreateWindow(frameless: false);

        // 操作
        window.SetFrameless(true);

        // 断言 - Options.Frameless 被同步更新
        await Assert.That(window.Options.Frameless).IsTrue();
        await Assert.That(stub.LastFramelessValue).IsTrue();
    }

    [Test]
    public async Task ForceReload_DelegatesToImpl()
    {
        // 安排
        var (window, stub) = CreateWindow();

        // 操作
        window.ForceReload();

        // 断言
        await Assert.That(stub.ForceReloadCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Flash_DelegatesToImpl()
    {
        // 安排
        var (window, stub) = CreateWindow();

        // 操作
        window.Flash(true);

        // 断言
        await Assert.That(stub.FlashCallCount).IsEqualTo(1);
        await Assert.That(stub.LastFlashValue).IsTrue();
    }

    [Test]
    public async Task Flash_False_DelegatesToImpl()
    {
        // 安排
        var (window, stub) = CreateWindow();

        // 操作
        window.Flash(false);

        // 断言
        await Assert.That(stub.FlashCallCount).IsEqualTo(1);
        await Assert.That(stub.LastFlashValue).IsFalse();
    }

    [Test]
    public async Task ForceReload_InterfaceDefaultImpl_DelegatesToReload()
    {
        // 安排 - 使用仅 override Reload 的 stub 验证接口默认实现
        var stub = new ReloadOnlyStub();
        IWebviewWindowImpl impl = stub;

        // 操作 - 调用接口默认实现 ForceReload
        impl.ForceReload();

        // 断言 - 默认实现委托给 Reload
        await Assert.That(stub.ReloadCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Flash_InterfaceDefaultImpl_DoesNotThrow()
    {
        // 安排
        IWebviewWindowImpl impl = new ReloadOnlyStub();

        // 操作 + 断言 - 默认实现为 no-op，不抛异常
        await Assert.That(() => impl.Flash(true)).ThrowsNothing();
        await Assert.That(() => impl.Flash(false)).ThrowsNothing();
    }

    [Test]
    public async Task SetScreen_CentresWindowOnWorkArea()
    {
        // 安排 - 窗口 400x300，工作区 (100,50,1200,800)
        var (window, stub) = CreateWindow();
        stub.SizeToReturn = (400, 300);
        var screen = new Screen
        {
            WorkAreaX = 100,
            WorkAreaY = 50,
            WorkAreaWidth = 1200,
            WorkAreaHeight = 800,
        };

        // 操作
        window.SetScreen(screen);

        // 断言 - 居中：x = 100 + (1200-400)/2 = 500；y = 50 + (800-300)/2 = 300
        await Assert.That(stub.LastPosition).IsEqualTo((500, 300));
    }

    [Test]
    public async Task SetScreen_Null_DoesNothing()
    {
        // 安排
        var (window, stub) = CreateWindow();

        // 操作
        window.SetScreen(null);

        // 断言
        await Assert.That(stub.PositionSetCount).IsEqualTo(0);
    }

    [Test]
    public async Task DisableSizeConstraints_SavesAndClearsConstraints()
    {
        // 安排
        var (window, stub) = CreateWindow();
        stub.MinSizeToReturn = (200, 150);
        stub.MaxSizeToReturn = (800, 600);

        // 操作
        window.DisableSizeConstraints();

        // 断言 - 保存原值后清零
        await Assert.That(stub.LastMinSize).IsEqualTo((0, 0));
        await Assert.That(stub.LastMaxSize).IsEqualTo((0, 0));
    }

    [Test]
    public async Task EnableSizeConstraints_RestoresSavedConstraints()
    {
        // 安排
        var (window, stub) = CreateWindow();
        stub.MinSizeToReturn = (200, 150);
        stub.MaxSizeToReturn = (800, 600);
        window.DisableSizeConstraints();

        // 操作
        window.EnableSizeConstraints();

        // 断言 - 恢复为禁用前的最小/最大尺寸
        await Assert.That(stub.LastMinSize).IsEqualTo((200, 150));
        await Assert.That(stub.LastMaxSize).IsEqualTo((800, 600));
    }

    [Test]
    public async Task DisableSizeConstraints_CalledTwice_KeepsOriginalConstraints()
    {
        // 安排
        var (window, stub) = CreateWindow();
        stub.MinSizeToReturn = (200, 150);
        stub.MaxSizeToReturn = (800, 600);
        window.DisableSizeConstraints();

        // 操作 - 禁用期间再次调用不应把 (0,0) 覆盖为保存值
        window.DisableSizeConstraints();
        window.EnableSizeConstraints();

        // 断言
        await Assert.That(stub.LastMinSize).IsEqualTo((200, 150));
        await Assert.That(stub.LastMaxSize).IsEqualTo((800, 600));
    }

    [Test]
    public async Task SetMinimiseButtonState_Disabled_DisablesMinimise()
    {
        // 安排
        var (window, stub) = CreateWindow();

        // 操作
        window.SetMinimiseButtonState(WindowButtonState.Disabled);

        // 断言
        await Assert.That(stub.LastMinimisable).IsFalse();
    }

    [Test]
    public async Task SetCloseButtonState_Hidden_DisablesClosable()
    {
        // 安排
        var (window, stub) = CreateWindow();

        // 操作
        window.SetCloseButtonState(WindowButtonState.Hidden);

        // 断言 - 接口默认实现将 Hidden 映射为不可关闭
        await Assert.That(stub.LastClosable).IsFalse();
    }

    [Test]
    public async Task GetNativeHandle_InterfaceDefault_ReturnsZero()
    {
        // 安排
        IWebviewWindowImpl impl = new ReloadOnlyStub();

        // 操作 + 断言
        await Assert.That(impl.GetNativeHandle()).IsEqualTo((nint)0);
    }

    [Test]
    public async Task OnWindowEvent_ReceivesPayloadAndCancelHandleStopsCallback()
    {
        // 安排
        var (window, _) = CreateWindow();
        WindowEvent? captured = null;
        var cancel = window.OnWindowEvent((uint)WindowEventType.WindowFocus, e => captured = e);

        // 操作
        window.Emit((uint)WindowEventType.WindowFocus, "payload");

        // 断言
        await Assert.That(captured).IsNotNull();
        await Assert.That(captured!.Window).IsSameReferenceAs(window);
        await Assert.That(captured.Type).IsEqualTo((uint)WindowEventType.WindowFocus);
        await Assert.That(captured.Data).IsEqualTo("payload");

        // 操作 - 取消订阅后不再触发
        cancel();
        captured = null;
        window.Emit((uint)WindowEventType.WindowFocus);

        // 断言
        await Assert.That(captured).IsNull();
    }

    [Test]
    public async Task RegisterHook_Cancel_StopsListenersAndFrontendDispatch()
    {
        // 安排
        var (window, _) = CreateWindow();
        var listenerCalled = false;
        window.RegisterHook((uint)WindowEventType.WindowFocus, e => e.Cancel());
        window.OnWindowEvent((uint)WindowEventType.WindowFocus, _ => listenerCalled = true);

        // 操作
        window.Emit((uint)WindowEventType.WindowFocus);

        // 断言 - 钩子取消后监听器不执行
        await Assert.That(listenerCalled).IsFalse();
    }

    [Test]
    public async Task RegisterHook_CancelHandle_StopsIntercepting()
    {
        // 安排
        var (window, _) = CreateWindow();
        var listenerCalled = false;
        var cancelHook = window.RegisterHook((uint)WindowEventType.WindowFocus, e => e.Cancel());
        window.OnWindowEvent((uint)WindowEventType.WindowFocus, _ => listenerCalled = true);
        cancelHook();

        // 操作
        window.Emit((uint)WindowEventType.WindowFocus);

        // 断言 - 钩子已移除，监听器恢复执行
        await Assert.That(listenerCalled).IsTrue();
    }

    [Test]
    public async Task Off_RemovesLegacyPayloadAndHookSubscriptions()
    {
        // 安排
        var (window, _) = CreateWindow();
        var eventType = (uint)WindowEventType.WindowFocus;
        var legacyCalls = 0;
        var payloadCalls = 0;
        var hookCalls = 0;
        window.On(eventType, () => legacyCalls++);
        window.OnWindowEvent(eventType, _ => payloadCalls++);
        window.RegisterHook(eventType, _ => hookCalls++);

        // 操作
        window.Off(eventType);
        window.Emit(eventType);

        // 断言
        await Assert.That(legacyCalls).IsEqualTo(0);
        await Assert.That(payloadCalls).IsEqualTo(0);
        await Assert.That(hookCalls).IsEqualTo(0);
    }

    [Test]
    public async Task Off_OnlyRemovesSpecifiedEventType()
    {
        // 安排
        var (window, _) = CreateWindow();
        var focusCalls = 0;
        var resizeCalls = 0;
        window.OnWindowEvent((uint)WindowEventType.WindowFocus, _ => focusCalls++);
        window.OnWindowEvent((uint)WindowEventType.WindowResized, _ => resizeCalls++);

        // 操作
        window.Off((uint)WindowEventType.WindowFocus);
        window.Emit((uint)WindowEventType.WindowFocus);
        window.Emit((uint)WindowEventType.WindowResized);

        // 断言
        await Assert.That(focusCalls).IsEqualTo(0);
        await Assert.That(resizeCalls).IsEqualTo(1);
    }

    [Test]
    public async Task Close_WithoutCancellation_CallsImplAndOnCloseOnce()
    {
        // 安排
        var (window, stub) = CreateWindow();
        var onCloseCount = 0;
        window.OnClose += _ => onCloseCount++;

        // 操作
        window.Close();

        // 断言
        await Assert.That(stub.CloseCallCount).IsEqualTo(1);
        await Assert.That(onCloseCount).IsEqualTo(1);
    }

    [Test]
    public async Task Close_WhenHookCancels_DoesNotCloseWindow()
    {
        // 安排
        var (window, stub) = CreateWindow();
        var closingCount = 0;
        var onCloseCount = 0;
        window.RegisterHook((uint)WindowEventType.WindowClosing, e =>
        {
            closingCount++;
            e.Cancel();
        });
        window.OnClose += _ => onCloseCount++;

        // 操作
        window.Close();

        // 断言
        await Assert.That(closingCount).IsEqualTo(1);
        await Assert.That(stub.CloseCallCount).IsEqualTo(0);
        await Assert.That(onCloseCount).IsEqualTo(0);
    }

    [Test]
    public async Task Close_WhenPayloadListenerCancels_DoesNotCloseWindow()
    {
        // 安排
        var (window, stub) = CreateWindow();
        window.OnWindowEvent((uint)WindowEventType.WindowClosing, e => e.Cancel());

        // 操作
        window.Close();

        // 断言
        await Assert.That(stub.CloseCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task RequestNativeClose_WhenCancelled_ReturnsTrueWithoutClosingImpl()
    {
        // 安排
        var (window, stub) = CreateWindow();
        window.On((uint)WindowEventType.WindowClosing, () => { });
        window.OnWindowEvent((uint)WindowEventType.WindowClosing, e => e.Cancel());

        // 操作
        var cancelled = window.RequestNativeClose();

        // 断言
        await Assert.That(cancelled).IsTrue();
        await Assert.That(stub.CloseCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task RequestNativeClose_WhenNotCancelled_ReturnsFalseWithoutCallingImpl()
    {
        // 安排 - 原生路径只做判定，默认销毁由平台消息处理完成，不能在此直接调用 Impl.Close。
        var (window, stub) = CreateWindow();

        // 操作
        var cancelled = window.RequestNativeClose();

        // 断言
        await Assert.That(cancelled).IsFalse();
        await Assert.That(stub.CloseCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task ForceClose_IgnoresCancelledClosingEvent()
    {
        // 安排
        var (window, stub) = CreateWindow();
        var closingCount = 0;
        window.RegisterHook((uint)WindowEventType.WindowClosing, e =>
        {
            closingCount++;
            e.Cancel();
        });

        // 操作
        window.ForceClose();

        // 断言 - 强制关闭不派发可取消事件，应用退出不能被业务钩子阻断。
        await Assert.That(closingCount).IsEqualTo(0);
        await Assert.That(stub.CloseCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Close_ReentrantFromClosingHook_ClosesOnlyOnce()
    {
        // 安排
        var (window, stub) = CreateWindow();
        var closingCount = 0;
        window.RegisterHook((uint)WindowEventType.WindowClosing, _ =>
        {
            closingCount++;
            window.Close();
        });

        // 操作
        window.Close();

        // 断言 - 重入请求被拦截，最外层未取消并完成一次关闭。
        await Assert.That(closingCount).IsEqualTo(1);
        await Assert.That(stub.CloseCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Close_WithNativeCloseCallback_DoesNotDispatchClosingTwice()
    {
        // 安排 - 某些平台 Impl.Close 会同步触发原生 close-request/windowShouldClose。
        var (window, stub) = CreateWindow();
        var closingCount = 0;
        var nativeResult = true;
        window.OnWindowEvent((uint)WindowEventType.WindowClosing, _ => closingCount++);
        stub.CloseAction = () => nativeResult = window.RequestNativeClose();

        // 操作
        window.Close();

        // 断言 - 平台重入看到已批准状态，不再重复派发关闭事件。
        await Assert.That(closingCount).IsEqualTo(1);
        await Assert.That(nativeResult).IsFalse();
        await Assert.That(stub.CloseCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task RegisterKeyBinding_MatchingKeys_InvokesCallback()
    {
        // 安排
        var (window, _) = CreateWindow();
        var count = 0;
        window.RegisterKeyBinding("Ctrl+K", () => count++);

        // 操作
        var handled = window.HandleWindowKeyDown(WindowKeyModifiers.Control, 0x4B);

        // 断言
        await Assert.That(handled).IsTrue();
        await Assert.That(count).IsEqualTo(1);
    }

    [Test]
    public async Task RegisterKeyBinding_NonMatchingModifiers_ReturnsFalse()
    {
        // 安排
        var (window, _) = CreateWindow();
        var count = 0;
        window.RegisterKeyBinding("Ctrl+K", () => count++);

        // 操作 - 仅按 K，无 Ctrl
        var handled = window.HandleWindowKeyDown(WindowKeyModifiers.None, 0x4B);

        // 断言
        await Assert.That(handled).IsFalse();
        await Assert.That(count).IsEqualTo(0);
    }

    [Test]
    public async Task RegisterKeyBinding_CancelHandle_StopsInvoking()
    {
        // 安排
        var (window, _) = CreateWindow();
        var count = 0;
        var cancel = window.RegisterKeyBinding("Ctrl+K", () => count++);
        cancel();

        // 操作
        var handled = window.HandleWindowKeyDown(WindowKeyModifiers.Control, 0x4B);

        // 断言
        await Assert.That(handled).IsFalse();
        await Assert.That(count).IsEqualTo(0);
    }
}

/// <summary>
/// 记录型 WebviewWindow 桩实现，记录关键方法调用次数和参数。
/// </summary>
internal sealed class RecordingWebviewWindowStub : IWebviewWindowImpl
{
    public uint Id { get; set; }

    // 记录字段
    public int FullscreenCallCount;
    public int UnFullscreenCallCount;
    public int MaximiseCallCount;
    public int UnMaximiseCallCount;
    public int SetFramelessCallCount;
    public bool LastFramelessValue;
    public int ReloadCallCount;
    public int ForceReloadCallCount;
    public int CloseCallCount;
    public int FlashCallCount;
    public bool LastFlashValue;

    // 返回值控制
    public bool FullscreenReturnValue;
    public bool MaximisedReturnValue;
    public (int Width, int Height) SizeToReturn = (0, 0);
    public (int Width, int Height) MinSizeToReturn = (0, 0);
    public (int Width, int Height) MaxSizeToReturn = (0, 0);

    // 位置/尺寸约束/按钮状态记录
    public (int X, int Y) LastPosition;
    public int PositionSetCount;
    public (int Width, int Height) LastMinSize;
    public (int Width, int Height) LastMaxSize;
    public bool LastMinimisable = true;
    public bool LastMaximisable = true;
    public bool LastClosable = true;
    public Action? CloseAction;

    public void SetTitle(string title) { }
    public void SetSize(int width, int height) { }
    public void SetMinSize(int width, int height) => LastMinSize = (width, height);
    public void SetMaxSize(int width, int height) => LastMaxSize = (width, height);
    public void SetPosition(int x, int y)
    {
        LastPosition = (x, y);
        PositionSetCount++;
    }
    public void Show() { }
    public void Hide() { }
    public void Maximise() => MaximiseCallCount++;
    public void UnMaximise() => UnMaximiseCallCount++;
    public void Minimise() { }
    public void UnMinimise() { }
    public void Fullscreen() => FullscreenCallCount++;
    public void UnFullscreen() => UnFullscreenCallCount++;
    public void Restore() { }
    public void Close()
    {
        CloseCallCount++;
        CloseAction?.Invoke();
    }
    public void Focus() { }
    public void ShowMenuBar() { }
    public void HideMenuBar() { }
    public void ToggleMenuBar() { }
    public void SetAlwaysOnTop(bool onTop) { }
    public void SetBackgroundColour(byte r, byte g, byte b, byte a) { }
    public void SetBackgroundColour(int r, int g, int b, int a) { }
    public bool IsFullscreen() => FullscreenReturnValue;
    public bool IsMaximised() => MaximisedReturnValue;
    public bool IsMinimised() => false;
    public bool IsVisible() => true;
    public bool IsFocused() => false;
    public void SetFrameless(bool frameless)
    {
        SetFramelessCallCount++;
        LastFramelessValue = frameless;
    }
    public void OpenDevTools() { }
    public void CloseDevTools() { }
    public void SetZoom(float zoom) { }
    public void SetZoomLevel(float level) { }
    public (int Width, int Height) GetSize() => SizeToReturn;
    public (int Width, int Height) GetContentSize() => (0, 0);
    public (int Width, int Height) GetMinSize() => MinSizeToReturn;
    public (int Width, int Height) GetMaxSize() => MaxSizeToReturn;
    public (int X, int Y) GetPosition() => (0, 0);
    public float GetZoom() => 1f;
    public float GetZoomLevel() => 0f;
    public void ExecJS(string js) { }
    public void GoBack() { }
    public void GoForward() { }
    public void Reload() => ReloadCallCount++;
    public void ForceReload() => ForceReloadCallCount++;
    public void Flash(bool enabled)
    {
        FlashCallCount++;
        LastFlashValue = enabled;
    }
    public void SetURL(string url) { }
    public void SetHTML(string html) { }
    public void Print() { }
    public void PrintToPDF(string path) { }
    public void SetMenu(Menu? menu) { }
    public void StartDrag() { }
    public void StartResize() { }
    public void SetEnabled(bool enabled) { }
    public void SetContentProtection(bool enabled) { }
    public void AttachAsModal(uint parentWindowId) { }
    public void SetResizable(bool resizable) { }
    public void SetMaximisable(bool maximisable) => LastMaximisable = maximisable;
    public void SetMinimisable(bool minimisable) => LastMinimisable = minimisable;
    public void SetClosable(bool closable) => LastClosable = closable;
    public void SetHasShadow(bool hasShadow) { }
    public void SetTitleBarStyle(TitleBarStyle style) { }
    public void Centre() { }
    public void SetDebuggingEnabled(bool enabled) { }
    public string GetURL() => string.Empty;
    public void LoadURL(string url) { }
    public void LoadHTML(string html) { }
}

/// <summary>
/// 仅实现 Reload 的桩，用于验证 ForceReload 的接口默认实现委托给 Reload。
/// 其余必需方法留空。
/// </summary>
internal sealed class ReloadOnlyStub : IWebviewWindowImpl
{
    public int ReloadCallCount;

    public uint Id => 0;

    // 与 RecordingWebviewWindowStub 共用 Get*/Set* 记录字段（默认值即可）
    public (int Width, int Height) SizeToReturn = (0, 0);
    public (int Width, int Height) MinSizeToReturn = (0, 0);
    public (int Width, int Height) MaxSizeToReturn = (0, 0);
    public bool LastMinimisable = true;
    public bool LastMaximisable = true;
    public bool LastClosable = true;
    public void SetTitle(string title) { }
    public void SetSize(int width, int height) { }
    public void SetMinSize(int width, int height) { }
    public void SetMaxSize(int width, int height) { }
    public void SetPosition(int x, int y) { }
    public void Show() { }
    public void Hide() { }
    public void Maximise() { }
    public void UnMaximise() { }
    public void Minimise() { }
    public void UnMinimise() { }
    public void Fullscreen() { }
    public void UnFullscreen() { }
    public void Restore() { }
    public void Close() { }
    public void Focus() { }
    public void ShowMenuBar() { }
    public void HideMenuBar() { }
    public void ToggleMenuBar() { }
    public void SetAlwaysOnTop(bool onTop) { }
    public void SetBackgroundColour(byte r, byte g, byte b, byte a) { }
    public void SetBackgroundColour(int r, int g, int b, int a) { }
    public bool IsFullscreen() => false;
    public bool IsMaximised() => false;
    public bool IsMinimised() => false;
    public bool IsVisible() => true;
    public bool IsFocused() => false;
    public void SetFrameless(bool frameless) { }
    public void OpenDevTools() { }
    public void CloseDevTools() { }
    public void SetZoom(float zoom) { }
    public void SetZoomLevel(float level) { }
    public (int Width, int Height) GetSize() => SizeToReturn;
    public (int Width, int Height) GetContentSize() => (0, 0);
    public (int Width, int Height) GetMinSize() => MinSizeToReturn;
    public (int Width, int Height) GetMaxSize() => MaxSizeToReturn;
    public (int X, int Y) GetPosition() => (0, 0);
    public float GetZoom() => 1f;
    public float GetZoomLevel() => 0f;
    public void ExecJS(string js) { }
    public void GoBack() { }
    public void GoForward() { }
    public void Reload() => ReloadCallCount++;
    public void SetURL(string url) { }
    public void SetHTML(string html) { }
    public void Print() { }
    public void PrintToPDF(string path) { }
    public void SetMenu(Menu? menu) { }
    public void StartDrag() { }
    public void StartResize() { }
    public void SetEnabled(bool enabled) { }
    public void SetContentProtection(bool enabled) { }
    public void AttachAsModal(uint parentWindowId) { }
    public void SetResizable(bool resizable) { }
    public void SetMaximisable(bool maximisable) => LastMaximisable = maximisable;
    public void SetMinimisable(bool minimisable) => LastMinimisable = minimisable;
    public void SetClosable(bool closable) => LastClosable = closable;
    public void SetHasShadow(bool hasShadow) { }
    public void SetTitleBarStyle(TitleBarStyle style) { }
    public void Centre() { }
    public void SetDebuggingEnabled(bool enabled) { }
    public string GetURL() => string.Empty;
    public void LoadURL(string url) { }
    public void LoadHTML(string html) { }
}
