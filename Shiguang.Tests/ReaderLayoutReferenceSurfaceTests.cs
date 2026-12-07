using Shiguang.Core.Reader.Layout;

namespace Shiguang.Tests;

/// <summary>
/// The executable pin for the B2 rendering review's ruling 1: the
/// layout engine lives in Core as a CAPABILITY layer, so the compiled
/// Core assembly must reference Avalonia.Base (where
/// Media/TextFormatting live) and must NOT carry references to the
/// view-layer assemblies (Controls, Markup/XAML, themes, dialogs) —
/// if engine code ever starts using a control, this test fails at
/// the assembly-reference level, not on someone's say-so.
/// </summary>
public sealed class ReaderLayoutReferenceSurfaceTests
{
    [Fact]
    public void CoreAssembly_ReferencesAvaloniaBase_ButNoViewLayerAssemblies()
    {
        var referenced = typeof(ChapterLayout).Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name!)
            .ToList();

        Assert.Contains("Avalonia.Base", referenced);

        var forbidden = referenced
            .Where(name =>
                name.StartsWith("Avalonia.Controls", StringComparison.Ordinal)
                || name.StartsWith("Avalonia.Markup", StringComparison.Ordinal)
                || name.StartsWith("Avalonia.Themes", StringComparison.Ordinal)
                || name.StartsWith("Avalonia.Dialogs", StringComparison.Ordinal)
                || name.StartsWith("Avalonia.DesignerSupport", StringComparison.Ordinal))
            .ToList();
        Assert.True(
            forbidden.Count == 0,
            $"Core must not reference view-layer Avalonia assemblies, found: {string.Join(", ", forbidden)}");
    }

    [Fact]
    public void EngineSources_UseOnlyAllowedAvaloniaNamespaces()
    {
        // Source-level companion to the assembly check: scan the
        // engine's own source files for using directives. The engine
        // directory is located relative to the test assembly by
        // walking up to the solution root.
        var root = FindSolutionRoot();
        var layoutDir = Path.Combine(root, "Shiguang.Core", "Reader", "Layout");
        Assert.True(Directory.Exists(layoutDir), $"Engine directory not found: {layoutDir}");

        var allowed = new[]
        {
            "Avalonia",                    // base geometry (Point/Size/Rect live in Avalonia.Base)
            "Avalonia.Media",
            "Avalonia.Media.TextFormatting",
        };
        var violations = new List<string>();
        foreach (var file in Directory.GetFiles(layoutDir, "*.cs"))
        {
            foreach (var line in File.ReadLines(file))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("using Avalonia", StringComparison.Ordinal))
                {
                    continue;
                }

                var ns = trimmed["using ".Length..].TrimEnd(';');
                if (!allowed.Contains(ns))
                {
                    violations.Add($"{Path.GetFileName(file)}: {ns}");
                }
            }
        }

        Assert.True(violations.Count == 0, $"Forbidden Avalonia usings in engine: {string.Join(", ", violations)}");
    }

    private static string FindSolutionRoot()
    {
        // Anchor on the test assembly's own location: under the xunit
        // console runner AppContext.BaseDirectory is the RUNNER's
        // directory, not the test assembly's.
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(ReaderLayoutReferenceSurfaceTests).Assembly.Location)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Shiguang.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Solution root not found.");
    }
}
