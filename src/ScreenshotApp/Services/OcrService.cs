using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using ScreenshotApp.Capture;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace ScreenshotApp.Services;

internal sealed record OcrLanguageOption(string Tag, string DisplayName);

internal readonly record struct OcrOutcome(bool Available, string Text);

/// <summary>
/// Text recognition using Windows' built-in <see cref="OcrEngine"/> (zero third-party dependencies, OS API).
/// </summary>
internal static class OcrService
{
    public static IReadOnlyList<OcrLanguageOption> GetAvailableLanguages()
    {
        var list = new List<OcrLanguageOption>();
        var available = OcrEngine.AvailableRecognizerLanguages;
        if (available.Count == 0) return list;

        list.Add(new OcrLanguageOption("", "Auto"));
        foreach (var lang in available)
            list.Add(new OcrLanguageOption(lang.LanguageTag, lang.DisplayName));
        return list;
    }

    public static async Task<OcrOutcome> RecognizeAsync(CapturedImage image, string? languageTag = null)
    {
        var engine = CreateEngine(languageTag);
        if (engine is null) return new OcrOutcome(false, "");

        var prepared = PrepareImage(image);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            prepared.Pixels.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            prepared.Width,
            prepared.Height,
            BitmapAlphaMode.Premultiplied);

        var result = await engine.RecognizeAsync(bitmap);
        if (result is null || result.Lines.Count == 0)
            return new OcrOutcome(true, "");

        string text = string.Join(
            Environment.NewLine,
            result.Lines.Select(l => l.Text.Trim()).Where(s => s.Length > 0));
        return new OcrOutcome(true, text);
    }

    private static OcrEngine? CreateEngine(string? languageTag)
    {
        if (!string.IsNullOrEmpty(languageTag))
        {
            try
            {
                var lang = new Language(languageTag);
                if (OcrEngine.IsLanguageSupported(lang))
                    return OcrEngine.TryCreateFromLanguage(lang);
            }
            catch (ArgumentException) { }
        }

        if (OcrEngine.TryCreateFromUserProfileLanguages() is { } userEngine)
            return userEngine;

        foreach (var lang in OcrEngine.AvailableRecognizerLanguages)
            if (OcrEngine.TryCreateFromLanguage(lang) is { } fallback)
                return fallback;

        return null;
    }

    /// <summary>
    /// Fits the region to <see cref="OcrEngine.MaxImageDimension"/>: scales down oversized crops and
    /// upscales small crops (up to 2x) so small UI text recognizes reliably.
    /// </summary>
    private static CapturedImage PrepareImage(CapturedImage image)
    {
        int maxDim = (int)OcrEngine.MaxImageDimension;
        int w = image.Width, h = image.Height;
        double scale = 1.0;

        if (w > maxDim || h > maxDim)
            scale = Math.Min((double)maxDim / w, (double)maxDim / h);
        else if (w < 1200 && h < 1200)
            scale = Math.Min(2.0, Math.Min((double)maxDim / w, (double)maxDim / h));

        int nw = Math.Max(1, (int)Math.Round(w * scale));
        int nh = Math.Max(1, (int)Math.Round(h * scale));
        if (nw == w && nh == h) return image;

        var device = CanvasDevice.GetSharedDevice();
        using var src = CanvasBitmap.CreateFromBytes(
            device, image.Pixels, w, h, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96);
        using var target = new CanvasRenderTarget(
            device, nw, nh, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
        using (var ds = target.CreateDrawingSession())
        {
            ds.DrawImage(src, new Rect(0, 0, nw, nh), new Rect(0, 0, w, h),
                1f, CanvasImageInterpolation.HighQualityCubic);
        }
        return new CapturedImage(target.GetPixelBytes(), nw, nh, image.ScreenX, image.ScreenY);
    }
}
