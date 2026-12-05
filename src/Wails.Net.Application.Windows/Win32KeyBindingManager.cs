using System.Runtime.InteropServices;
using Wails.Net.Application.Managers;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Wails.Net.Application.Platform;

/// <summary>
/// Win32 平台快捷键绑定管理器实现。
/// 对应 Wails v3 Go 版本 pkg/services/keys/ 模块。
/// 通过 CsWin32 源生成器调用 RegisterHotKey/UnregisterHotKey Win32 API 注册全局热键，
/// 在窗口过程收到 WM_HOTKEY 消息时由 HandleHotKey 分发到对应回调。
/// </summary>
public sealed class Win32KeyBindingManager : IKeyBindingManager, IDisposable
{
    /// <summary>
    /// MOD_ALT 修饰键常量（0x0001）。
    /// </summary>
    private const HOT_KEY_MODIFIERS ModAlt = (HOT_KEY_MODIFIERS)0x0001;

    /// <summary>
    /// MOD_CONTROL 修饰键常量（0x0002）。
    /// </summary>
    private const HOT_KEY_MODIFIERS ModControl = (HOT_KEY_MODIFIERS)0x0002;

    /// <summary>
    /// MOD_SHIFT 修饰键常量（0x0004）。
    /// </summary>
    private const HOT_KEY_MODIFIERS ModShift = (HOT_KEY_MODIFIERS)0x0004;

    /// <summary>
    /// MOD_WIN 修饰键常量（0x0008）。
    /// </summary>
    private const HOT_KEY_MODIFIERS ModWin = (HOT_KEY_MODIFIERS)0x0008;

    /// <summary>
    /// MOD_NOREPEAT 修饰键常量（0x4000），防止按键按住时重复触发。
    /// </summary>
    private const HOT_KEY_MODIFIERS ModNorepeat = (HOT_KEY_MODIFIERS)0x4000;

    /// <summary>
    /// VK_F1 虚拟键码基值（0x70），F1-F24 为 0x70-0x87。
    /// </summary>
    private const uint VkF1 = 0x70;

    /// <summary>
    /// 用于生成唯一热键 ID 的静态计数器，起始值为 0，首次自增后返回 1。
    /// </summary>
    private static int s_nextHotKeyId = 0;

    /// <summary>
    /// 注册热键所用的 Win32 窗口句柄。
    /// </summary>
    private readonly HWND _hwnd;

    /// <summary>
    /// 热键 ID 到回调的映射表。
    /// </summary>
    private readonly Dictionary<int, Action> _hotkeys = new();

    /// <summary>
    /// accelerator 字符串到热键 ID 的映射表（忽略大小写）。
    /// </summary>
    private readonly Dictionary<string, int> _acceleratorToId = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 保护共享状态的锁对象。
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// 标记是否已释放。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 构造 Win32KeyBindingManager 实例。
    /// </summary>
    /// <param name="hwnd">用于注册热键的窗口句柄。</param>
    public Win32KeyBindingManager(nint hwnd)
    {
        _hwnd = new HWND(hwnd);
    }

    /// <summary>
    /// 构造无窗口句柄的 Win32KeyBindingManager 实例。
    /// 使用线程级热键注册，WM_HOTKEY 消息投递到线程消息队列，
    /// 由 WindowsPlatformApp.Run() 的消息循环处理。
    /// </summary>
    public Win32KeyBindingManager()
    {
        _hwnd = HWND.Null;
    }

    /// <inheritdoc />
    public void RegisterKeyBinding(string accelerator, Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        if (string.IsNullOrWhiteSpace(accelerator))
        {
            throw new ArgumentException("快捷键描述不能为空。", nameof(accelerator));
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        var (modifiers, vk) = ParseAccelerator(accelerator);
        var id = Interlocked.Increment(ref s_nextHotKeyId);

        lock (_lock)
        {
            // 若该 accelerator 已注册，先注销旧绑定。
            if (_acceleratorToId.TryGetValue(accelerator, out var oldId))
            {
                PInvoke.UnregisterHotKey(_hwnd, oldId);
                _hotkeys.Remove(oldId);
                _acceleratorToId.Remove(accelerator);
            }

            if (!PInvoke.RegisterHotKey(_hwnd, id, modifiers, vk))
            {
                var error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(
                    $"注册快捷键失败: {accelerator}，错误码: {error}");
            }

            _hotkeys[id] = callback;
            _acceleratorToId[accelerator] = id;
        }
    }

    /// <inheritdoc />
    public void UnregisterKeyBinding(string accelerator)
    {
        if (string.IsNullOrWhiteSpace(accelerator))
        {
            return;
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            if (!_acceleratorToId.TryGetValue(accelerator, out var id))
            {
                return;
            }

            PInvoke.UnregisterHotKey(_hwnd, id);
            _hotkeys.Remove(id);
            _acceleratorToId.Remove(accelerator);
        }
    }

    /// <inheritdoc />
    public void HandleHotKey(int hotkeyId)
    {
        if (_disposed)
        {
            return;
        }

        Action? callback;
        lock (_lock)
        {
            if (!_hotkeys.TryGetValue(hotkeyId, out callback))
            {
                return;
            }
        }

        callback?.Invoke();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_lock)
        {
            foreach (var id in _hotkeys.Keys)
            {
                PInvoke.UnregisterHotKey(_hwnd, id);
            }

            _hotkeys.Clear();
            _acceleratorToId.Clear();
        }

        _disposed = true;
    }

    /// <summary>
    /// 解析 accelerator 字符串为修饰键标志和虚拟键码（复用 <see cref="AcceleratorParser"/>）。
    /// </summary>
    /// <param name="accelerator">快捷键描述字符串。</param>
    /// <returns>修饰键标志和虚拟键码的元组。</returns>
    /// <exception cref="ArgumentException">无法解析的修饰键或主键。</exception>
    private static (HOT_KEY_MODIFIERS Modifiers, uint Vk) ParseAccelerator(string accelerator)
    {
        var (modifiers, vk) = AcceleratorParser.Parse(accelerator);
        // 默认附加 MOD_NOREPEAT 防止按住重复触发。
        return ((HOT_KEY_MODIFIERS)((uint)modifiers | (uint)ModNorepeat), vk);
    }
}
