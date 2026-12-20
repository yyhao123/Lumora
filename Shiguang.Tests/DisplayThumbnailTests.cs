using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using SkiaSharp;

namespace Shiguang.Tests;

/// <summary>
/// Display thumbnails (2026-12-20): a 1-2 MB phone photo inlined
/// whole as base64 took 6-7 s to open on device. Display now uses
/// a width-&lt;=1080 thumbnail; the stored reference and the
/// original file are untouched, and the save pull must map the
/// thumbnail bytes back to the original reference — never persist
/// the thumbnail into the body.
/// </summary>
public sealed class DisplayThumbnailTests
{
    [Fact]
    public void LargePhoto_DisplaysAsThumbnail_AndSavePullRestoresOriginalReference()
    {
        var (service, stored, originalPath, originalBytes) = SetupLargePhoto();
        var body = $"正文\n\n![image]({stored})";

        var display = service.ToDisplayMarkdown(body);

        Assert.Contains("![image](data:image/jpeg;base64,", display);
        // The whole point: display form is a fraction of the
        // original base64, and the decoded thumbnail is capped.
        Assert.True(display.Length < originalBytes.Length,
            $"display {display.Length} chars vs original {originalBytes.Length} bytes");
        var thumb = DecodeDataUri(display);
        Assert.True(thumb.Width <= 1080, $"thumb width {thumb.Width}");
        Assert.Equal(810, thumb.Height);

        // Save pull: exact original reference back, no base64,
        // no thumbnail bytes in the body.
        Assert.Equal(body, service.FromDisplayMarkdown(display));
        // Original file untouched.
        Assert.Equal(originalBytes, File.ReadAllBytes(originalPath));
    }

    [Fact]
    public void ThumbnailMapping_SurvivesRestart_ViaDiskRegistry()
    {
        var (service, stored, _, _) = SetupLargePhoto();
        var body = $"![image]({stored})";
        var display = service.ToDisplayMarkdown(body);

        // A fresh process (new service instance, empty memory
        // registry) between display and save must still resolve
        // the thumbnail from the on-disk sidecar registry.
        var restarted = new EditorDocumentService(
            new StorageOptions(LastDatabasePath!));
        Assert.Equal(body, restarted.FromDisplayMarkdown(display));
    }

    [Fact]
    public void ExifRotatedPhoto_ThumbnailIsUpright()
    {
        // 3000x1500 stored pixels, EXIF orientation 6 (rotate 90 CW
        // to display): the WebView showed it portrait; the
        // thumbnail must bake that in or it appears sideways.
        var jpeg = WithExifOrientation(MakeNoisyJpeg(3000, 1500), 6);
        var (service, stored, _, _) = SetupPhoto(jpeg, "photo_exif.jpg");

        var display = service.ToDisplayMarkdown($"![image]({stored})");
        var thumb = DecodeDataUri(display);
        Assert.Equal(1080, thumb.Width);
        Assert.Equal(2160, thumb.Height);
        Assert.Equal($"![image]({stored})", service.FromDisplayMarkdown(display));
    }

    [Fact]
    public void SmallImage_KeepsOriginalBytesIdentity()
    {
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        var (service, stored, _, _) = SetupPhoto(png, "small_deadbeef.png");
        var body = $"![image]({stored})";

        var display = service.ToDisplayMarkdown(body);
        Assert.Contains(Convert.ToBase64String(png), display);
        Assert.Equal(body, service.FromDisplayMarkdown(display));
    }

    [Fact]
    public void LargeTransparentPng_ThumbnailStaysPng()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(
            2400, 1600, SKColorType.Rgba8888, SKAlphaType.Premul));
        var pixels = new byte[2400 * 1600 * 4];
        new Random(7).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 128;
        }

        System.Runtime.InteropServices.Marshal.Copy(
            pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var png = encoded.ToArray();
        Assert.True(png.Length > 300 * 1024, $"fixture png {png.Length} bytes");
        var (service, stored, _, _) = SetupPhoto(png, "alpha_deadbeef.png");

        var display = service.ToDisplayMarkdown($"![image]({stored})");
        Assert.Contains("data:image/png;base64,", display);
        Assert.True(DecodeDataUri(display).Width <= 1080);
        Assert.Equal($"![image]({stored})", service.FromDisplayMarkdown(display));
    }

    [Fact]
    public void InsertPath_DisplayDataUri_IsThumbnailAndMapsBack()
    {
        var (service, stored, _, originalBytes) = SetupLargePhoto();

        var dataUri = service.ToDisplayImageDataUri(stored);
        Assert.NotNull(dataUri);
        Assert.True(dataUri!.Length < originalBytes.Length);
        Assert.Equal(
            $"![image]({stored})",
            service.FromDisplayMarkdown($"![image]({dataUri})"));
        Assert.Null(service.ToDisplayImageDataUri("attachments/nope/missing.jpg"));
    }

    private static string? LastDatabasePath;

    private static (EditorDocumentService, string, string, byte[]) SetupLargePhoto()
        => SetupPhoto(MakeNoisyJpeg(4000, 3000), "20261220_120000_deadbeef.jpg");

    private static (EditorDocumentService, string, string, byte[]) SetupPhoto(
        byte[] bytes, string fileName)
    {
        var root = Path.Combine(
            Path.GetTempPath(), "shiguang-thumb-tests", Guid.NewGuid().ToString("N"));
        var entryFolder = Path.Combine(root, "attachments", "abc123");
        Directory.CreateDirectory(entryFolder);
        var path = Path.Combine(entryFolder, fileName);
        File.WriteAllBytes(path, bytes);
        LastDatabasePath = Path.Combine(root, "shiguang.db");
        var service = new EditorDocumentService(new StorageOptions(LastDatabasePath));
        return (service, $"attachments/abc123/{fileName}", path, bytes);
    }

    /// <summary>Photo-like fixture: per-pixel noise so JPEG stays large.</summary>
    private static byte[] MakeNoisyJpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(
            width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var pixels = new byte[width * height * 4];
        new Random(42).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
        }

        System.Runtime.InteropServices.Marshal.Copy(
            pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        var bytes = encoded.ToArray();
        Assert.True(bytes.Length > 300 * 1024, $"fixture jpeg {bytes.Length} bytes");
        return bytes;
    }

    private static byte[] WithExifOrientation(byte[] jpeg, ushort orientation)
    {
        // Minimal EXIF APP1: "Exif\0\0" + little-endian TIFF with a
        // single Orientation (0x0112) SHORT entry.
        var tiff = new byte[]
        {
            (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, // header, IFD at 8
            1, 0,                                     // one entry
            0x12, 0x01, 3, 0, 1, 0, 0, 0,             // tag, SHORT, count 1
            (byte)orientation, 0, 0, 0,               // value
            0, 0, 0, 0,                               // next IFD
        };
        var payload = "Exif\0\0"u8.ToArray().Concat(tiff).ToArray();
        var segment = new byte[4 + payload.Length];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        var length = payload.Length + 2;
        segment[2] = (byte)(length >> 8);
        segment[3] = (byte)length;
        payload.CopyTo(segment, 4);
        // Insert right after the SOI marker.
        return jpeg[..2].Concat(segment).Concat(jpeg[2..]).ToArray();
    }

    private static SKBitmap DecodeDataUri(string displayMarkdown)
    {
        var start = displayMarkdown.IndexOf("base64,", StringComparison.Ordinal) + 7;
        var end = displayMarkdown.IndexOf(')', start);
        var bytes = Convert.FromBase64String(displayMarkdown[start..end]);
        return SKBitmap.Decode(bytes)
            ?? throw new InvalidOperationException("thumbnail did not decode");
    }
}
