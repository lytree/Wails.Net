using Wails.Net.Application.Options;
using Wails.Net.Application.Windows;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Wails.Net.Application.Platform;

/// <summary>
/// 原生标题栏主题切换按钮（Wails.Net 扩展）：在系统「最小化」按钮左侧自绘一个方形按钮，
/// 点击在「按系统 → 暗黑 → 明亮」三态间循环，并驱动应用级 <see cref="ThemeMode"/>。
/// 全部绘制基于 Win32 GDI（CsWin32），不依赖 System.Drawing / GDI+。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么自绘 NC 区域</b>：Win32 原生标题栏的按钮由 DWM / 主题引擎绘制，没有公开的
/// 「插入自定义按钮」API，因此只能在 <c>WM_NCPAINT</c> 里于系统绘制完成后叠加绘制，
/// 并在 <c>WM_NCLBUTTONDOWN</c> / <c>WM_NCLBUTTONUP</c> 中拦截落在按钮矩形内的点击
/// （不转交 <c>DefWindowProc</c>，避免点击被解释为拖动窗口）。
/// </para>
/// <para>
/// <b>绘制约束</b>：Windows 11 的标题栏可能是 Mica / 亚克力（背景由 DWM 采样壁纸合成），
/// 常态只绘制前景图形，不做背景填充；悬停 / 按下时通过内存 DIB 预乘 Alpha 像素 + <c>AlphaBlend</c>
/// 叠加半透明圆角矩形，避免「一块实色补丁」。
/// </para>
/// </remarks>
internal sealed class Win32TitleBarThemeButton
{
    /// <summary>
    /// <c>WM_GETTITLEBARINFOEX</c>（0x033F）：获取标题栏及其按钮矩形。
    /// </summary>
    internal const uint WmGetTitleBarInfoEx = 0x033F;

    /// <summary>
    /// <c>TITLEBARINFOEX</c> 结构大小：cbSize(4) + rcTitleBar(16) + rgstate[6](24) + rgrect[6](96)。
    /// </summary>
    internal const int TitleBarInfoExSize = 140;

    /// <summary>
    /// <c>rgrect</c> 数组相对结构起始的偏移（cbSize + rcTitleBar + rgstate）。
    /// </summary>
    internal const int CaptionRectsOffset = 44;

    /// <summary>
    /// 最小化按钮在 <c>rgrect</c> 中的实测索引（Windows 11 下索引 2 为最小化按钮）。
    /// </summary>
    internal const int MinimizeButtonIndex = 2;

    private const int RectSize = 16;

    private readonly HWND _hwnd;

    private bool _hover;
    private bool _pressed;

    /// <summary>
    /// 构造主题按钮。
    /// </summary>
    /// <param name="hwnd">所属窗口句柄。</param>
    /// <param name="enabled">
    /// 是否启用。<c>false</c> 时所有方法均为空操作（无边框窗口、未开启选项、非 Windows 标题栏样式）。
    /// </param>
    public Win32TitleBarThemeButton(HWND hwnd, bool enabled)
    {
        _hwnd = hwnd;
        Enabled = enabled;
    }

    /// <summary>
    /// 按钮是否启用。关闭后不绘制、不响应命中。
    /// </summary>
    public bool Enabled { get; }

    /// <summary>
    /// 按主题模式循环切换：按系统 → 暗黑 → 明亮 → 按系统。
    /// </summary>
    internal static ThemeMode Cycle(ThemeMode mode) => ThemeModeCycle.Next(mode);

    /// <summary>
    /// 由窗口矩形、标题栏矩形、最小化按钮矩形推算本按钮矩形（全部为屏幕坐标）。
    /// </summary>
    internal static bool TryComputeLayout(RECT titleBarRect, RECT minimizeButtonRect, out RECT rect)
    {
        rect = default;

        var height = minimizeButtonRect.bottom - minimizeButtonRect.top;
        var width = minimizeButtonRect.right - minimizeButtonRect.left;
        if (height <= 0 || width <= 0)
        {
            return false;
        }

        var size = height;
        var left = minimizeButtonRect.left - size;

        if (left - titleBarRect.left < size * 2 || size < 12)
        {
            return false;
        }

        rect = new RECT
        {
            left = left,
            top = minimizeButtonRect.top,
            right = minimizeButtonRect.left,
            bottom = minimizeButtonRect.bottom,
        };
        return true;
    }

    /// <summary>
    /// 在窗口非客户区 DC 上绘制按钮。应在 <c>DefWindowProc(WM_NCPAINT)</c> 之后调用。
    /// </summary>
    public bool Paint(HDC hdc, ThemeMode mode, bool dark)
    {
        if (!Enabled || _hwnd.IsNull)
        {
            return false;
        }

        if (!TryGetScreenRect(out var screenRect) || !PInvoke.GetWindowRect(_hwnd, out var windowRect))
        {
            return false;
        }

        var rect = new RECT
        {
            left = screenRect.left - windowRect.left,
            top = screenRect.top - windowRect.top,
            right = screenRect.right - windowRect.left,
            bottom = screenRect.bottom - windowRect.top,
        };

        if (rect.right - rect.left < 12 || rect.bottom - rect.top < 12)
        {
            return false;
        }

        try
        {
            Draw(hdc, rect, mode, dark, _hover, _pressed);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Wails.Net] 主题按钮绘制失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 判断屏幕坐标点是否落在按钮内。
    /// </summary>
    public bool Contains(int x, int y)
    {
        if (!Enabled)
        {
            return false;
        }

        return TryGetScreenRect(out var rect)
            && x >= rect.left && x < rect.right && y >= rect.top && y < rect.bottom;
    }

    /// <summary>
    /// 处理 <c>WM_NCLBUTTONDOWN</c>：命中按钮则进入按下态并消费消息。
    /// </summary>
    public bool HandleButtonDown(int x, int y)
    {
        if (!Contains(x, y))
        {
            _pressed = false;
            return false;
        }

        _pressed = true;
        _hover = true;
        return true;
    }

    /// <summary>
    /// 处理 <c>WM_NCLBUTTONUP</c>：在按钮上抬起则切换主题模式。
    /// </summary>
    public bool HandleButtonUp(int x, int y)
    {
        if (!_pressed)
        {
            return false;
        }

        var inside = Contains(x, y);
        _pressed = false;

        if (!inside)
        {
            return false;
        }

        var app = Application.Get();
        if (app is not null)
        {
            app.SetThemeMode(Cycle(app.ThemeMode));
        }

        return true;
    }

    /// <summary>
    /// 处理 <c>WM_NCMOUSEMOVE</c>：刷新悬停态。
    /// </summary>
    public bool UpdateHover(int x, int y)
    {
        if (!Enabled)
        {
            return false;
        }

        var inside = Contains(x, y);
        if (!inside)
        {
            _pressed = false;
        }

        if (_hover == inside)
        {
            return false;
        }

        _hover = inside;
        return true;
    }

    /// <summary>
    /// 清除悬停 / 按下态。
    /// </summary>
    public bool ResetState()
    {
        if (!_hover && !_pressed)
        {
            return false;
        }

        _hover = false;
        _pressed = false;
        return true;
    }

    private unsafe bool TryGetScreenRect(out RECT rect)
    {
        rect = default;

        if (_hwnd.IsNull)
        {
            return false;
        }

        var buffer = stackalloc byte[TitleBarInfoExSize];
        new Span<byte>(buffer, TitleBarInfoExSize).Clear();
        *(int*)buffer = TitleBarInfoExSize;

        _ = PInvoke.SendMessage(_hwnd, WmGetTitleBarInfoEx, default, (LPARAM)(nint)buffer);

        var titleBarRect = *(RECT*)(buffer + sizeof(int));
        var minimizeRect = *(RECT*)(buffer + CaptionRectsOffset + (MinimizeButtonIndex * RectSize));
        return TryComputeLayout(titleBarRect, minimizeRect, out rect);
    }

    /// <summary>
    /// 使用纯 Win32 GDI 绘制悬停 / 按下半透明背景与当前模式图标。
    /// 参数矩形坐标与传入的 <paramref name="hdc"/> 坐标系一致。
    /// </summary>
    internal static unsafe void Draw(HDC hdc, RECT rect, ThemeMode mode, bool dark, bool hover, bool pressed)
    {
        var width = rect.right - rect.left;
        var height = rect.bottom - rect.top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (pressed || hover)
        {
            DrawHoverOverlay(hdc, rect, width, height, dark, pressed);
        }

        var fgR = dark ? 243 : 32;
        var fgG = dark ? 243 : 32;
        var fgB = dark ? 243 : 32;
        var fgColor = Win32BitmapHelper.ColorRef(fgR, fgG, fgB);

        var hBrush = PInvoke.CreateSolidBrush(fgColor);
        var size = Math.Min(width, height) * 0.42;
        var penWidth = Math.Max(1, (int)Math.Round(size * 0.075));
        var hPen = PInvoke.CreatePen(PEN_STYLE.PS_GEOMETRIC | PEN_STYLE.PS_SOLID, penWidth, fgColor);
        if (hBrush.IsNull || hPen.IsNull)
        {
            if (!hBrush.IsNull) PInvoke.DeleteObject(hBrush);
            if (!hPen.IsNull) PInvoke.DeleteObject(hPen);
            return;
        }

        var oldBrush = PInvoke.SelectObject(hdc, hBrush);
        var oldPen = PInvoke.SelectObject(hdc, hPen);

        try
        {
            var centerX = rect.left + (width / 2);
            var centerY = rect.top + (height / 2);
            var half = size / 2.0;
            var left = (int)Math.Round(centerX - half);
            var top = (int)Math.Round(centerY - half);
            var right = (int)Math.Round(centerX + half);
            var bottom = (int)Math.Round(centerY + half);

            switch (mode)
            {
                case ThemeMode.Light:
                    DrawSun(hdc, centerX, centerY, size);
                    break;

                case ThemeMode.Dark:
                    DrawMoon(hdc, left, top, right, bottom, size, hBrush);
                    break;

                default:
                    DrawAuto(hdc, left, top, right, bottom, centerX);
                    break;
            }
        }
        finally
        {
            PInvoke.SelectObject(hdc, oldBrush);
            PInvoke.SelectObject(hdc, oldPen);
            PInvoke.DeleteObject(hBrush);
            PInvoke.DeleteObject(hPen);
        }
    }

    private static unsafe void DrawHoverOverlay(HDC hdc, RECT rect, int width, int height, bool dark, bool pressed)
    {
        var alpha = pressed ? 46 : (dark ? 26 : 18);
        var channel = dark ? 255 : 0;
        // 预乘 Alpha（AlphaBlend + AC_SRC_ALPHA 要求源像素预乘）。
        var pre = (channel * alpha) / 255;
        var pixels = new byte[width * height * 4];
        const int radius = 4;

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // 圆角外部像素保持 alpha=0 全透明。
                var dx = x < radius ? radius - 1 - x : (x >= width - radius ? x - (width - radius) : 0);
                var dy = y < radius ? radius - 1 - y : (y >= height - radius ? y - (height - radius) : 0);
                if (dx > 0 && dy > 0 && (dx * dx) + (dy * dy) > (radius - 1) * (radius - 1))
                {
                    continue;
                }

                var i = (y * width + x) * 4;
                pixels[i] = (byte)pre;     // B
                pixels[i + 1] = (byte)pre; // G
                pixels[i + 2] = (byte)pre; // R
                pixels[i + 3] = (byte)alpha;
            }
        }

        var hbmp = Win32BitmapHelper.CreateHBitmapFromBgra(pixels, width, height);
        if (hbmp.IsNull)
        {
            return;
        }

        var memDc = PInvoke.CreateCompatibleDC(hdc);
        if (memDc.IsNull)
        {
            PInvoke.DeleteObject(hbmp);
            return;
        }

        var old = PInvoke.SelectObject(memDc, hbmp);
        try
        {
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0, // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = 1, // AC_SRC_ALPHA
            };
            _ = PInvoke.AlphaBlend(hdc, rect.left, rect.top, width, height, memDc, 0, 0, width, height, blend);
        }
        finally
        {
            PInvoke.SelectObject(memDc, old);
            PInvoke.DeleteObject(hbmp);
            PInvoke.DeleteDC(memDc);
        }
    }

    private static unsafe void DrawSun(HDC hdc, double centerX, double centerY, double size)
    {
        var coreRadius = size * 0.26;
        _ = PInvoke.Ellipse(
            hdc,
            (int)Math.Round(centerX - coreRadius),
            (int)Math.Round(centerY - coreRadius),
            (int)Math.Round(centerX + coreRadius),
            (int)Math.Round(centerY + coreRadius));

        var innerRadius = size * 0.38;
        var outerRadius = size * 0.5;
        for (var i = 0; i < 8; i++)
        {
            var angle = Math.PI * i / 4.0;
            var dx = Math.Cos(angle);
            var dy = Math.Sin(angle);
            PInvoke.MoveToEx(
                hdc,
                (int)Math.Round(centerX + (dx * innerRadius)),
                (int)Math.Round(centerY + (dy * innerRadius)),
                null);
            _ = PInvoke.LineTo(
                hdc,
                (int)Math.Round(centerX + (dx * outerRadius)),
                (int)Math.Round(centerY + (dy * outerRadius)));
        }
    }

    private static void DrawMoon(HDC hdc, int left, int top, int right, int bottom, double size, HBRUSH brush)
    {
        var offset = size * 0.42;
        var outer = PInvoke.CreateEllipticRgn(left, top, right, bottom);
        var punch = PInvoke.CreateEllipticRgn(
            (int)Math.Round(left + offset),
            (int)Math.Round(top - (offset * 0.55)),
            (int)Math.Round(right + offset),
            (int)Math.Round(bottom - (offset * 0.55)));

        if (outer.IsNull || punch.IsNull)
        {
            if (!outer.IsNull) PInvoke.DeleteObject(outer);
            if (!punch.IsNull) PInvoke.DeleteObject(punch);
            return;
        }

        try
        {
            _ = PInvoke.CombineRgn(outer, outer, punch, RGN_COMBINE_MODE.RGN_DIFF);
            _ = PInvoke.FillRgn(hdc, outer, brush);
        }
        finally
        {
            PInvoke.DeleteObject(outer);
            PInvoke.DeleteObject(punch);
        }
    }

    private static void DrawAuto(HDC hdc, int left, int top, int right, int bottom, double centerX)
    {
        // 右半填充（从底边中点逆时针经右侧到顶边中点）+ 圆环描边。
        _ = PInvoke.Pie(
            hdc, left, top, right, bottom,
            (int)Math.Round(centerX), bottom,
            (int)Math.Round(centerX), top);
        _ = PInvoke.Ellipse(hdc, left, top, right, bottom);
    }
}
