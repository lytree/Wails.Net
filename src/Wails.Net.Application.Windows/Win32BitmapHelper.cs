using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Graphics.Imaging;
using Windows.Win32.System.Com;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Wails.Net.Application.Windows;

/// <summary>
/// 纯 Win32 / WIC 位图与图标工具：替代 System.Drawing.Common 的图像解码、PNG 编码、HBITMAP/HICON 创建。
/// 仅依赖基础运行时（Microsoft.NETCore.App）与 CsWin32，不依赖 Windows Desktop 运行时。
/// </summary>
internal static unsafe class Win32BitmapHelper
{
    /// <summary>GUID_WICPixelFormat32bppBGRA。</summary>
    private static readonly Guid PixelFormat32BppBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    /// <summary>CLSID_WICImagingFactory。</summary>
    private static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");

    private static readonly uint[] CrcTable = BuildCrcTable();

    [ThreadStatic]
    private static bool t_comInitialized;

    /// <summary>确保当前线程已初始化 COM（不配对 CoUninitialize，保持线程生命周期内有效）。</summary>
    internal static void EnsureComInitialized()
    {
        if (t_comInitialized)
        {
            return;
        }

        _ = PInvoke.CoInitialize();
        t_comInitialized = true;
    }

    /// <summary>将 RGB 分量转换为 Win32 COLORREF（0x00BBGGRR）。</summary>
    internal static COLORREF ColorRef(int r, int g, int b)
        => (COLORREF)(uint)((r & 0xFF) | ((g & 0xFF) << 8) | ((b & 0xFF) << 16));

    /// <summary>通过 WIC 将图像字节解码为自上而下排列的 32bpp BGRA 像素缓冲。</summary>
    internal static bool TryDecodeToBgra(byte[] imageData, out int width, out int height, out byte[] bgra)
    {
        width = 0;
        height = 0;
        bgra = [];
        if (imageData is null || imageData.Length == 0)
        {
            return false;
        }

        try
        {
            EnsureComInitialized();
            var hr = PInvoke.CoCreateInstance(in ClsidWicImagingFactory, null, CLSCTX.CLSCTX_INPROC_SERVER, out IWICImagingFactory? factory);
            if (hr.Failed || factory is null)
            {
                return false;
            }

            IWICBitmapDecoder decoder;
            fixed (byte* pData = imageData)
            {
                // SHCreateMemStream 在创建时复制数据到内部缓冲，固定字节数组仅需覆盖本次调用。
                var stream = PInvoke.SHCreateMemStream(pData, (uint)imageData.Length);
                if (stream is null)
                {
                    return false;
                }

                decoder = factory.CreateDecoderFromStream(stream, Guid.Empty, WICDecodeOptions.WICDecodeMetadataCacheOnLoad);
            }
            decoder.GetFrame(0, out var frame);
            factory.CreateFormatConverter(out var converter);
            converter.Initialize(
                frame,
                PixelFormat32BppBgra,
                WICBitmapDitherType.WICBitmapDitherTypeNone,
                null,
                0.0,
                WICBitmapPaletteType.WICBitmapPaletteTypeCustom);

            converter.GetSize(out var w, out var h);
            if (w == 0 || h == 0 || w > 32768 || h > 32768)
            {
                return false;
            }

            var stride = checked((int)w * 4);
            var buffer = new byte[checked(stride * (int)h)];
            converter.CopyPixels(null, (uint)stride, buffer);

            width = (int)w;
            height = (int)h;
            bgra = buffer;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>创建调用方拥有的 32bpp HBITMAP（可随后 DeleteObject 释放）。</summary>
    internal static HBITMAP CreateHBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = width,
                biHeight = -height, // 负高度：自上而下 DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
                biSizeImage = (uint)(width * height * 4),
            },
        };

        void* bits = null;
        var hbmp = PInvoke.CreateDIBSection(default(HDC), &bmi, DIB_USAGE.DIB_RGB_COLORS, &bits, default(HANDLE), 0);
        if (hbmp.IsNull || bits == null)
        {
            return default;
        }

        fixed (byte* src = bgra)
        {
            Buffer.MemoryCopy(src, bits, width * height * 4L, bgra.Length);
        }

        return hbmp;
    }

    /// <summary>从编码图像字节创建调用方拥有的 HBITMAP。</summary>
    internal static HBITMAP CreateHBitmapFromImageBytes(byte[] imageBytes)
    {
        if (!TryDecodeToBgra(imageBytes, out var width, out var height, out var bgra))
        {
            return default;
        }

        return CreateHBitmapFromBgra(bgra, width, height);
    }

    /// <summary>从 32bpp BGRA 像素创建 HICON（调用方负责 DestroyIcon）。</summary>
    internal static HICON CreateHIconFromBgra(byte[] bgra, int width, int height)
    {
        // CreateIcon 需要自下而上（bottom-up）像素行；AND 掩码每行按 16 位边界对齐，此处全部置 0（由 alpha 通道决定透明）。
        var stride = width * 4;
        var maskStride = ((width + 15) / 16) * 2;
        var xorBytes = new byte[stride * height];
        var andBytes = new byte[maskStride * height];

        for (var row = 0; row < height; row++)
        {
            Buffer.BlockCopy(bgra, row * stride, xorBytes, (height - 1 - row) * stride, stride);
        }

        fixed (byte* pAnd = andBytes)
        fixed (byte* pXor = xorBytes)
        {
            return PInvoke.CreateIcon(default(HINSTANCE), width, height, 1, 32, pAnd, pXor);
        }
    }

    /// <summary>从编码图像字节创建 HICON（调用方负责 DestroyIcon）。</summary>
    internal static HICON CreateHIconFromImageBytes(byte[] imageBytes)
    {
        if (!TryDecodeToBgra(imageData: imageBytes, width: out var width, height: out var height, bgra: out var bgra))
        {
            return default;
        }

        return CreateHIconFromBgra(bgra, width, height);
    }

    /// <summary>纯 BCL ZLibStream + CRC32 将自上而下 32bpp BGRA 编码为 RGBA PNG。</summary>
    internal static byte[] EncodeBgraToPng(byte[] bgra, int width, int height)
    {
        var raw = new byte[(width * 4 + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * (width * 4 + 1);
            raw[rowOffset] = 0; // filter type 0 (None)
            for (var x = 0; x < width; x++)
            {
                var src = (y * width + x) * 4;
                var dst = rowOffset + 1 + (x * 4);
                raw[dst] = bgra[src + 2];     // R
                raw[dst + 1] = bgra[src + 1]; // G
                raw[dst + 2] = bgra[src];     // B
                raw[dst + 3] = bgra[src + 3]; // A
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }

            compressed = ms.ToArray();
        }

        var ihdr = new byte[13];
        WriteBigEndian32(ihdr, 0, (uint)width);
        WriteBigEndian32(ihdr, 4, (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA color type

        using var output = new MemoryStream();
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        WritePngChunk(output, "IHDR", ihdr);
        WritePngChunk(output, "IDAT", compressed);
        WritePngChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        Span<byte> lengthBytes = stackalloc byte[4];
        WriteBigEndian32(lengthBytes, 0, (uint)data.Length);
        output.Write(lengthBytes);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes, 0, typeBytes.Length);
        output.Write(data, 0, data.Length);

        var crc = 0xFFFFFFFFu;
        foreach (var b in typeBytes)
        {
            crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        }

        foreach (var b in data)
        {
            crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        }

        crc ^= 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        WriteBigEndian32(crcBytes, 0, crc);
        output.Write(crcBytes);
    }

    private static void WriteBigEndian32(Span<byte> span, int offset, uint value)
    {
        span[offset] = (byte)(value >> 24);
        span[offset + 1] = (byte)(value >> 16);
        span[offset + 2] = (byte)(value >> 8);
        span[offset + 3] = (byte)value;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
            }

            table[i] = c;
        }

        return table;
    }
}
