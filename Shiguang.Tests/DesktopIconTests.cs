namespace Shiguang.Tests;

/// <summary>
/// Desktop app icon (2026-12-16): the PC title bar showed the
/// Avalonia template's blue-circle icon because MainWindow pointed
/// at Assets/avalonia-logo.ico and Shiguang.Desktop had no
/// ApplicationIcon. The Shiguang icon (generated from the 1024x1024
/// Assets/app-icon.png, same artwork as the Android launcher) is
/// stored as base64 text for the text-only snapshot push channel
/// and decoded at build time, mirroring the WenKai fonts.
/// </summary>
public sealed class DesktopIconTests
{
    private static readonly int[] ExpectedSizes = [16, 24, 32, 48, 64, 128, 256];

    [Fact]
    public void IconBase64_DecodesToMultiSizeIco()
    {
        var bytes = DecodeIcon();

        // ICONDIR: reserved 0, type 1 (icon), entry count.
        Assert.Equal(0, BitConverter.ToUInt16(bytes, 0));
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 2));
        Assert.Equal(ExpectedSizes.Length, BitConverter.ToUInt16(bytes, 4));

        var sizes = new List<int>();
        for (var i = 0; i < ExpectedSizes.Length; i++)
        {
            var entry = 6 + i * 16;
            // Width/height bytes; 0 means 256.
            var width = bytes[entry] == 0 ? 256 : bytes[entry];
            var height = bytes[entry + 1] == 0 ? 256 : bytes[entry + 1];
            Assert.Equal(width, height);
            Assert.Equal(32, BitConverter.ToUInt16(bytes, entry + 6));

            var imageBytes = BitConverter.ToUInt32(bytes, entry + 8);
            var imageOffset = BitConverter.ToUInt32(bytes, entry + 12);
            Assert.True(imageOffset + imageBytes <= bytes.Length);

            // Every entry is a PNG (Vista+ icon format); its IHDR
            // dimensions must match the directory entry.
            ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            Assert.True(bytes.AsSpan((int)imageOffset, 8).SequenceEqual(pngSignature));
            Assert.Equal(width, ReadBigEndianInt32(bytes, (int)imageOffset + 16));
            Assert.Equal(height, ReadBigEndianInt32(bytes, (int)imageOffset + 20));

            sizes.Add(width);
        }

        Assert.Equal(ExpectedSizes, sizes);
    }

    [Fact]
    public void DecodedIcon_MatchesBase64Source()
    {
        // Building Shiguang.App (a test-project reference) runs the
        // DecodeAppIcon target, so the decoded file must exist and
        // be byte-identical to the base64 source of truth.
        var decodedPath = Path.Combine(
            FindRepoRoot(), "Shiguang.App", "Assets", "shiguang.ico");
        Assert.True(File.Exists(decodedPath), $"Missing decoded icon: {decodedPath}");
        Assert.Equal(DecodeIcon(), File.ReadAllBytes(decodedPath));
    }

    [Fact]
    public void MainWindow_UsesShiguangIconNotAvaloniaTemplate()
    {
        var axaml = ReadRepoFile("Shiguang.App", "Views", "MainWindow.axaml");
        Assert.Contains("Icon=\"/Assets/shiguang.ico\"", axaml);
        Assert.DoesNotContain("avalonia-logo", axaml);
    }

    [Fact]
    public void DesktopProject_SetsApplicationIcon()
    {
        var csproj = ReadRepoFile("Shiguang.Desktop", "Shiguang.Desktop.csproj");
        Assert.Contains(
            "<ApplicationIcon>..\\Shiguang.App\\Assets\\shiguang.ico</ApplicationIcon>",
            csproj);
    }

    [Fact]
    public void AppProject_DecodesIconAndExcludesTemplateIcon()
    {
        var csproj = ReadRepoFile("Shiguang.App", "Shiguang.App.csproj");
        Assert.Contains("DecodeAppIcon", csproj);
        Assert.Contains("Assets\\shiguang.ico.b64.*.txt", csproj);
        Assert.Contains("<AvaloniaResource Include=\"Assets\\shiguang.ico\" />", csproj);
        // The template icon and the base64 source must not ship.
        Assert.Contains("Assets\\avalonia-logo.ico", csproj);
        Assert.Contains("Assets\\*.b64.*.txt", csproj);
    }

    private static byte[] DecodeIcon()
    {
        var text = ReadRepoFile(
            "Shiguang.App", "Assets", "shiguang.ico.b64.00.txt");
        return Convert.FromBase64String(text);
    }

    private static int ReadBigEndianInt32(byte[] bytes, int offset) =>
        (bytes[offset] << 24) | (bytes[offset + 1] << 16) |
        (bytes[offset + 2] << 8) | bytes[offset + 3];

    private static string ReadRepoFile(params string[] parts) =>
        File.ReadAllText(Path.Combine([FindRepoRoot(), .. parts]));

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
    }
}
