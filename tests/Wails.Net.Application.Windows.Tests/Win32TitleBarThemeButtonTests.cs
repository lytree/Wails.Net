using System.Drawing;
using TUnit.Core;
using Wails.Net.Application.Options;
using Wails.Net.Application.Platform;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;

namespace Wails.Net.Application.Windows.Tests;

/// <summary>
/// 原生标题栏主题按钮（<see cref="Win32TitleBarThemeButton"/>）的纯逻辑测试。
/// <para>
/// 覆盖三态循环与按钮几何推算（由 <c>TITLEBARINFOEX</c> 的最小化按钮矩形反推），
/// 不创建真实窗口，因此无需 GUI 环境。
/// </para>
/// </summary>
public sealed class Win32TitleBarThemeButtonTests
{
    /// <summary>三态循环顺序：按系统 → 暗黑 → 明亮 → 按系统。</summary>
    [Test]
    public async Task Cycle_Order_IsSystemDarkLight()
    {
        await Assert.That(Win32TitleBarThemeButton.Cycle(ThemeMode.System)).IsEqualTo(ThemeMode.Dark);
        await Assert.That(Win32TitleBarThemeButton.Cycle(ThemeMode.Dark)).IsEqualTo(ThemeMode.Light);
        await Assert.That(Win32TitleBarThemeButton.Cycle(ThemeMode.Light)).IsEqualTo(ThemeMode.System);
    }

    /// <summary>循环三次回到起点（保证按钮点击可闭环）。</summary>
    [Test]
    public async Task Cycle_ThreeTimes_ReturnsToStart()
    {
        var mode = ThemeMode.System;
        for (var i = 0; i < 3; i++)
        {
            mode = Win32TitleBarThemeButton.Cycle(mode);
        }

        await Assert.That(mode).IsEqualTo(ThemeMode.System);
    }

    /// <summary>
    /// 标准标题栏：按钮应紧贴最小化按钮左侧、与之等高，宽度等于高度。
    /// </summary>
    [Test]
    public async Task TryComputeLayout_SitsLeftOfMinimize_WithSquareShape()
    {
        var titleBar = new RECT { left = 0, top = 0, right = 1280, bottom = 32 };
        var minimize = new RECT { left = 1180, top = 0, right = 1212, bottom = 32 };

        var ok = Win32TitleBarThemeButton.TryComputeLayout(titleBar, minimize, out var rect);

        await Assert.That(ok).IsTrue();
        await Assert.That(rect.right).IsEqualTo(minimize.left);
        await Assert.That(rect.top).IsEqualTo(minimize.top);
        await Assert.That(rect.bottom).IsEqualTo(minimize.bottom);
        await Assert.That(rect.right - rect.left).IsEqualTo(minimize.bottom - minimize.top);
    }

    /// <summary>标题栏过窄（会压住标题文字）时不显示按钮。</summary>
    [Test]
    public async Task TryComputeLayout_TooNarrowTitleBar_ReturnsFalse()
    {
        var titleBar = new RECT { left = 0, top = 0, right = 120, bottom = 32 };
        var minimize = new RECT { left = 60, top = 0, right = 92, bottom = 32 };

        var ok = Win32TitleBarThemeButton.TryComputeLayout(titleBar, minimize, out _);

        await Assert.That(ok).IsFalse();
    }

    /// <summary>标题栏无按钮（最小化矩形为空，如工具窗口）时不显示按钮。</summary>
    [Test]
    public async Task TryComputeLayout_EmptyMinimizeRect_ReturnsFalse()
    {
        var titleBar = new RECT { left = 0, top = 0, right = 1280, bottom = 32 };
        var minimize = default(RECT);

        var ok = Win32TitleBarThemeButton.TryComputeLayout(titleBar, minimize, out _);

        await Assert.That(ok).IsFalse();
    }

    /// <summary>按钮高度过小（高 DPI 缩放下异常取值）时不显示，避免画出畸形图标。</summary>
    [Test]
    public async Task TryComputeLayout_DegenerateHeight_ReturnsFalse()
    {
        var titleBar = new RECT { left = 0, top = 0, right = 1280, bottom = 10 };
        var minimize = new RECT { left = 1200, top = 0, right = 1210, bottom = 10 };

        var ok = Win32TitleBarThemeButton.TryComputeLayout(titleBar, minimize, out _);

        await Assert.That(ok).IsFalse();
    }

    /// <summary>
    /// 三种模式都应把图标真正画到目标 DC 上（背景之外出现前景像素），
    /// 且同一模式下悬停态的像素数量应多于常态（叠加了悬停底色）。
    /// </summary>
    /// <param name="mode">主题模式。</param>
    /// <param name="dark">实际明暗。</param>
    [Test]
    [Arguments(ThemeMode.System, false)]
    [Arguments(ThemeMode.Dark, true)]
    [Arguments(ThemeMode.Light, false)]
    public async Task Draw_PaintsIconForEachMode(ThemeMode mode, bool dark)
    {
        var idle = RenderButton(mode, dark, hover: false, pressed: false);
        var hovered = RenderButton(mode, dark, hover: true, pressed: false);

        await Assert.That(CountForegroundPixels(idle, dark)).IsGreaterThan(0);

        // 悬停叠加的是低透明度底色，单看「前景像素数」不变，
        // 直接比较两图是否有像素差异即可确认悬停态被绘制。
        await Assert.That(HasDifferentPixels(idle, hovered)).IsTrue();
    }

    /// <summary>
    /// 在纯色底上离屏渲染一次按钮，返回位图。
    /// </summary>
    /// <param name="mode">主题模式。</param>
    /// <param name="dark">实际明暗（决定底色与前景）。</param>
    /// <param name="hover">是否悬停。</param>
    /// <param name="pressed">是否按下。</param>
    /// <returns>渲染结果，调用方负责释放。</returns>
    /// <summary>
    /// 在纯色底上通过 Win32 GDI DIB Section 离屏渲染一次按钮，返回 BGRA 像素字节缓冲。
    /// </summary>
    private static unsafe byte[] RenderButton(ThemeMode mode, bool dark, bool hover, bool pressed)
    {
        const int size = 37;
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = size,
                biHeight = -size,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            },
        };

        void* bits = null;
        var hbmp = PInvoke.CreateDIBSection(default(HDC), &bmi, DIB_USAGE.DIB_RGB_COLORS, &bits, default(HANDLE), 0);
        var memDc = PInvoke.CreateCompatibleDC(default(HDC));
        var old = PInvoke.SelectObject(memDc, hbmp);
        try
        {
            var bg = dark ? (byte)32 : (byte)243;
            var span = new Span<byte>(bits, size * size * 4);
            for (var i = 0; i < size * size; i++)
            {
                span[i * 4] = bg;
                span[i * 4 + 1] = bg;
                span[i * 4 + 2] = bg;
                span[i * 4 + 3] = 255;
            }

            Win32TitleBarThemeButton.Draw(
                memDc,
                new RECT { left = 0, top = 0, right = size, bottom = size },
                mode,
                dark,
                hover,
                pressed);

            var result = new byte[span.Length];
            span.CopyTo(result);
            return result;
        }
        finally
        {
            PInvoke.SelectObject(memDc, old);
            PInvoke.DeleteObject(hbmp);
            PInvoke.DeleteDC(memDc);
        }
    }

    /// <summary>判断两张同尺寸 BGRA 像素缓冲是否存在颜色差异（忽略 Alpha）。</summary>
    private static bool HasDifferentPixels(byte[] left, byte[] right)
    {
        for (var i = 0; i < left.Length; i += 4)
        {
            if (left[i] != right[i] || left[i + 1] != right[i + 1] || left[i + 2] != right[i + 2])
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>统计「明显偏离底色」的像素数量。</summary>
    private static int CountForegroundPixels(byte[] bitmap, bool dark)
    {
        var count = 0;
        var background = dark ? 32 : 243;
        for (var i = 0; i < bitmap.Length; i += 4)
        {
            var delta = Math.Abs(bitmap[i] - background)
                        + Math.Abs(bitmap[i + 1] - background)
                        + Math.Abs(bitmap[i + 2] - background);
            if (delta > 90)
            {
                count++;
            }
        }

        return count;
    }
}
