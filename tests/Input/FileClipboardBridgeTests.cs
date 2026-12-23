using System.Buffers.Binary;
using MoonlightHub.Core;
using SkiaSharp;

namespace MoonlightHub.Tests;

internal static class FileClipboardBridgeTests
{
    /// <summary>注册文件快传图片位图附带与输入法缓存过滤的纯内存单元测试。</summary>
    /// <param name="tests">全局测试列表。</param>
    internal static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("微信输入法 ClipboardTmp 临时文件被识别为缓存并跳过外发", RecognizesWeTypeClipboardTmp));
        tests.Add(("飞书图片与桌面图片不会被误判为输入法缓存", AllowsLarkAndUserImages));
        tests.Add(("常见图片扩展名识别正确且非图片扩展名被排除", DetectsSupportedImageExtensions));
        tests.Add(("PNG 图片保留原字节并生成带白底合成的 24 位 DIB", BuildsDibAndKeepsOriginalPng));
        tests.Add(("非 4 字节对齐宽度的 JPEG 正确生成对齐后的 DIB 与 PNG", BuildsDibWithStridePaddingForJpeg));
        tests.Add(("损坏或空字节不会抛出异常而是安全回退", ReturnsNullForInvalidImageBytes));
    }

    private static void RecognizesWeTypeClipboardTmp()
    {
        Program.Assert(
            FileClipboardBridge.IsTransientClipboardCache([@"C:\Users\32541\AppData\LocalLow\Tencent\WeType\ClipboardTmp\1797481711235_d.png"]),
            "必须识别标准 WeType ClipboardTmp 路径");
        Program.Assert(
            FileClipboardBridge.IsTransientClipboardCache(["C:/Users/linzhenxiong/AppData/LocalLow/TENCENT/wetype/clipboardtmp/1797481267993_d.jpg"]),
            "大小写和斜杠变化也应被识别");
        Program.Assert(
            !FileClipboardBridge.IsTransientClipboardCache([]),
            "空列表不应返回 true");
    }

    private static void AllowsLarkAndUserImages()
    {
        Program.Assert(
            !FileClipboardBridge.IsTransientClipboardCache([@"C:\Users\linzhenxiong\AppData\Roaming\LarkShell\sdk_storage\abc\resources\images\img_v3_demo.jpg"]),
            "飞书图片路径不应被过滤");
        Program.Assert(
            !FileClipboardBridge.IsTransientClipboardCache([@"C:\Users\linzhenxiong\Desktop\photo.png"]),
            "桌面图片不应被过滤");
        Program.Assert(
            !FileClipboardBridge.IsTransientClipboardCache([
                @"C:\Users\32541\AppData\LocalLow\Tencent\WeType\ClipboardTmp\1_d.png",
                @"C:\Users\32541\Desktop\normal.png"
            ]),
            "混合普通文件时不应整体忽略");
    }

    private static void DetectsSupportedImageExtensions()
    {
        foreach (var path in new[] { "a.png", "a.JPG", "a.jpeg", "a.bmp", "a.gif", "a.webp" })
            Program.Assert(FileClipboardBridge.IsSupportedImageFile(path), $"应支持图片扩展名: {path}");
        foreach (var path in new[] { "", "a.pdf", "a.zip", "a.txt", "noext" })
            Program.Assert(!FileClipboardBridge.IsSupportedImageFile(path), $"不应将非图片当作图片: {path}");
    }

    private static void BuildsDibAndKeepsOriginalPng()
    {
        using var bmp = new SKBitmap(new SKImageInfo(2, 2, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        // 顶行：(0,0) 纯红，(1,0) 全透明（应白底合成为白色）
        // 底行：(0,1) 半透明纯蓝 alpha=128，(1,1) 纯绿
        bmp.SetPixel(0, 0, new SKColor(255, 0, 0, 255));
        bmp.SetPixel(1, 0, new SKColor(10, 20, 30, 0));
        bmp.SetPixel(0, 1, new SKColor(0, 0, 255, 128));
        bmp.SetPixel(1, 1, new SKColor(0, 255, 0, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        var originalPng = encoded.ToArray();

        var result = FileClipboardBridge.BuildClipboardImage(originalPng);
        Program.Assert(result != null, "有效 PNG 必须成功生成剪贴板位图");
        Program.Assert(result!.Png.SequenceEqual(originalPng), "TopLeft PNG 必须原样保留原始字节");

        // 宽度 2 的 24 位行步长应为 ((2*3)+3)&~3 = 8，总大小 40 + 8*2 = 56
        var dib = result.Dib;
        Program.Assert(dib.Length == 56, $"DIB 字节数应为 56，实际为 {dib.Length}");
        Program.Assert(BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4)) == 40, "BITMAPINFOHEADER 大小应为 40");
        Program.Assert(BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4)) == 2, "DIB 宽度应为 2");
        Program.Assert(BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4)) == 2, "DIB 高度应为 2（自底向上）");
        Program.Assert(BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14, 2)) == 24, "DIB 位深应为 24");

        // 自底向上：第 0 行对应原图 y=1；第 1 行对应原图 y=0
        var row0 = 40;
        // (0,1): B=255, G=0, R=0, A=128 白底合成 => B=255, G=127, R=127
        Program.Assert(dib[row0 + 0] == 255 && dib[row0 + 1] == 127 && dib[row0 + 2] == 127, "半透明像素白底合成不正确");
        // (1,1): 纯绿 => B=0, G=255, R=0
        Program.Assert(dib[row0 + 3] == 0 && dib[row0 + 4] == 255 && dib[row0 + 5] == 0, "纯绿像素不正确");

        var row1 = 40 + 8;
        // (0,0): 纯红 => B=0, G=0, R=255
        Program.Assert(dib[row1 + 0] == 0 && dib[row1 + 1] == 0 && dib[row1 + 2] == 255, "纯红像素不正确");
        // (1,0): 全透明 => 白色 (255, 255, 255)
        Program.Assert(dib[row1 + 3] == 255 && dib[row1 + 4] == 255 && dib[row1 + 5] == 255, "全透明像素应合成为白色");
    }

    private static void BuildsDibWithStridePaddingForJpeg()
    {
        using var bmp = new SKBitmap(new SKImageInfo(5, 3, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(new SKColor(12, 34, 56));
        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 95);
        var jpeg = encoded.ToArray();

        var result = FileClipboardBridge.BuildClipboardImage(jpeg);
        Program.Assert(result != null, "有效 JPEG 必须成功生成剪贴板位图");
        // 5 * 3 = 15 => 4 字节对齐 stride = 16，总大小 40 + 16*3 = 88
        Program.Assert(result!.Dib.Length == 88, $"5x3 24位 DIB 大小应为 88，实际为 {result.Dib.Length}");
        // 生成的 PNG 必须可再解码回 5x3
        using var decodedPng = SKBitmap.Decode(result.Png);
        Program.Assert(decodedPng != null && decodedPng.Width == 5 && decodedPng.Height == 3, "JPEG 转换出的 PNG 尺寸必须为 5x3");
    }

    private static void ReturnsNullForInvalidImageBytes()
    {
        Program.Assert(FileClipboardBridge.BuildClipboardImage([]) == null, "空字节应返回 null");
        Program.Assert(FileClipboardBridge.BuildClipboardImage("not an image"u8.ToArray()) == null, "无效字节应返回 null");
    }
}
