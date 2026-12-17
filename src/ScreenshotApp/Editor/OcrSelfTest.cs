#if DEBUG
using System.Diagnostics;
using System.Drawing;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using ScreenshotApp.Capture;
using ScreenshotApp.Services;
using Windows.Graphics.DirectX;

namespace ScreenshotApp.Editor;

/// <summary>
/// Debug-only OCR check, run with <c>ScreenshotApp.exe --selftest-ocr</c>. Renders text with Win2D,
/// runs the real crop + <see cref="OcrService"/> path, and logs PASS/FAIL to log.txt.
/// </summary>
internal static class OcrSelfTest
{
    public static async Task<bool> RunAsync()
    {
        bool allOk = true;
        void Check(string name, bool pass, string detail = "")
        {
            allOk &= pass;
            Log.Info($"SELFTEST {(pass ? "PASS" : "FAIL")}  {name}  {detail}");
        }

        var langs = OcrService.GetAvailableLanguages();
        Check("OCR languages available", langs.Count > 0, $"count={langs.Count}");

        // Render a synthetic screenshot with two text blocks: a headline and a small 12px UI label.
        const int W = 640, H = 300;
        var device = CanvasDevice.GetSharedDevice();
        CapturedImage shot;
        using (var target = new CanvasRenderTarget(device, W, H, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
        {
            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(Colors.White);
                using var big = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 24 };
                using var small = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 12 };
                ds.DrawText("Hello ScreenshotApp\nSecond line 12345", 30, 30, Colors.Black, big);
                ds.DrawText("Small UI text copy test", 30, 160, Colors.Black, small);
            }
            shot = new CapturedImage(target.GetPixelBytes(), W, H, 0, 0);
        }

        // 1. Sub-region crop around the multi-line block
        var sw = Stopwatch.StartNew();
        var topCrop = ImageExporter.Render(shot, Array.Empty<Model.Annotation>(), new RectangleF(20, 20, 340, 100));
        var topRes = await OcrService.RecognizeAsync(topCrop);
        sw.Stop();
        Check("Multi-line region OCR",
            topRes.Available && topRes.Text.Contains("Hello", StringComparison.OrdinalIgnoreCase)
            && topRes.Text.Contains("12345", StringComparison.Ordinal)
            && topRes.Text.Contains('\n'),
            $"ms={sw.ElapsedMilliseconds} text={topRes.Text.Replace("\r", "").Replace("\n", "\\n")}");

        // 2. Sub-region crop around the small 12px UI label
        sw.Restart();
        var smallCrop = ImageExporter.Render(shot, Array.Empty<Model.Annotation>(), new RectangleF(20, 150, 240, 40));
        var smallRes = await OcrService.RecognizeAsync(smallCrop);
        sw.Stop();
        Check("Small 12px UI text OCR",
            smallRes.Available && smallRes.Text.Contains("Small", StringComparison.OrdinalIgnoreCase)
            && smallRes.Text.Contains("test", StringComparison.OrdinalIgnoreCase),
            $"ms={sw.ElapsedMilliseconds} text={smallRes.Text}");

        // 3. Blank region returns empty text without error
        var blankCrop = ImageExporter.Render(shot, Array.Empty<Model.Annotation>(), new RectangleF(450, 200, 150, 80));
        var blankRes = await OcrService.RecognizeAsync(blankCrop);
        Check("Blank region returns empty", blankRes.Available && string.IsNullOrWhiteSpace(blankRes.Text),
            $"text='{blankRes.Text}'");

        Log.Info($"SELFTEST OCR {(allOk ? "ALL PASS" : "FAILED")}");
        return allOk;
    }
}
#endif
