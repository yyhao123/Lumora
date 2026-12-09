using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiguang.Core.About;

/// <summary>One third-party component credited on the About page, with its full license text.</summary>
public sealed record LicenseEntry(
    string Name,
    string Version,
    string License,
    string? Note,
    string FullText);

/// <summary>
/// Loader for the 开源许可与致谢 catalog. The data file
/// (About/licenses.json, embedded at build time) is GENERATED from the
/// actually-restored NuGet packages — nuspec license expressions,
/// package copyright lines, package-shipped license files — by
/// tools/generate-licenses.py; it is never hand-written from memory
/// (plan §3 item 7). Regenerate it whenever a dependency version moves.
/// </summary>
public static class LicenseCatalog
{
    /// <summary>Logical name of the embedded license catalog resource.</summary>
    public const string ResourceName = "Shiguang.Core.About.licenses.json";

    public static IReadOnlyList<LicenseEntry> LoadEmbedded()
    {
        var assembly = typeof(LicenseCatalog).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded license catalog '{ResourceName}' is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static IReadOnlyList<LicenseEntry> Parse(string json)
    {
        // Source-generated metadata (trimming phase 2) carrying the
        // same case-insensitive option the reflection call used —
        // see LicenseJsonContext.
        var entries = JsonSerializer.Deserialize(json, LicenseJsonContext.Default.ListLicenseEntryDto)
            ?? throw new InvalidOperationException("License catalog JSON did not parse.");
        return entries
            .Select(entry => new LicenseEntry(
                entry.Name ?? string.Empty,
                entry.Version ?? string.Empty,
                entry.License ?? string.Empty,
                entry.Note,
                entry.FullText ?? string.Empty))
            .ToList();
    }
}

/// <summary>Wire shape of one licenses.json element; mapped onto <see cref="LicenseEntry"/> by <see cref="LicenseCatalog.Parse"/>.</summary>
internal sealed class LicenseEntryDto
{
    public string? Name { get; set; }

    public string? Version { get; set; }

    public string? License { get; set; }

    public string? Note { get; set; }

    [JsonPropertyName("fullText")]
    public string? FullText { get; set; }
}
