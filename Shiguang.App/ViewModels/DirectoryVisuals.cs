using Avalonia.Media;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Entities;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Semantic AI-grant badge kinds (mockup screen 1): the colour is the
/// danger signal, identical on mobile rows and desktop chips.
/// ReadWrite = amber, Read = green, WriteOnly = grey dashed,
/// Off = grey with lock, Warning = a diary directory opened to
/// reading (danger tint, overrides the level colour).
/// </summary>
public enum DirectoryBadgeKind
{
    /// <summary>Subdirectory row: no badge of its own, inherits the root's.</summary>
    None,
    Off,
    Read,
    ReadWrite,
    WriteOnly,
    Warning,
}

/// <summary>
/// Directory icon/colour catalog (mockup screen 2: 6 icons, 6
/// colours). Keys persist in DiaryDirectory.Icon/Color and already
/// ride the sync directory payload (icon/color, nullable), so a
/// choice made on one device shows on the other. Unknown/null keys
/// fall back by kind — life diary book+amber, knowledge folder+blue —
/// so pre-existing directories render sensibly before anyone edits
/// them, and a future client's new key degrades to the fallback
/// instead of breaking the row.
/// </summary>
public static class DirectoryVisuals
{
    public sealed record IconOption(string Key, string PathData);

    public sealed record ColorOption(string Key, string Hex);

    // Stroke paths on a 24x24 grid, no arc commands (Avalonia arc
    // parsing deforms icons; circles are beziers).
    public static readonly IReadOnlyList<IconOption> Icons =
    [
        new("book",
            "M12,5.2 C9.6,3.7 6.2,3.4 3.6,3.8 L3.6,19.2 C6.2,18.8 9.6,19.1 12,20.6 " +
            "C14.4,19.1 17.8,18.8 20.4,19.2 L20.4,3.8 C17.8,3.4 14.4,3.7 12,5.2 Z M12,5.2 L12,20.6"),
        new("code",
            "M8.5,8 L4,12 L8.5,16 M15.5,8 L20,12 L15.5,16 M13.6,4.8 L10.4,19.2"),
        new("work",
            "M4,8 L20,8 L20,19 L4,19 Z M9,8 L9,5.6 C9,4.7 9.7,4 10.6,4 L13.4,4 " +
            "C14.3,4 15,4.7 15,5.6 L15,8 M4,13 L20,13"),
        new("quote",
            "M4.5,17.5 L4.5,11 C4.5,7.8 6.4,5.4 9.8,4.6 L10.3,7 C8.6,7.5 7.7,8.6 7.6,10 " +
            "L10.2,10 L10.2,17.5 Z M13.8,17.5 L13.8,11 C13.8,7.8 15.7,5.4 19.1,4.6 L19.6,7 " +
            "C17.9,7.5 17,8.6 16.9,10 L19.5,10 L19.5,17.5 Z"),
        new("folder",
            "M3.5,6.2 C3.5,5.3 4.2,4.6 5.1,4.6 L9.4,4.6 L11.4,7.2 L18.9,7.2 " +
            "C19.8,7.2 20.5,7.9 20.5,8.8 L20.5,17.8 C20.5,18.7 19.8,19.4 18.9,19.4 " +
            "L5.1,19.4 C4.2,19.4 3.5,18.7 3.5,17.8 Z"),
        new("doc",
            "M7,3.5 L13.8,3.5 L17.8,7.5 L17.8,20.5 L7,20.5 Z M13.8,3.5 L13.8,7.5 L17.8,7.5 " +
            "M9.6,12.2 L15.2,12.2 M9.6,15.6 L15.2,15.6"),
    ];

    // Muted to sit inside the app's neutral grey/amber scale (amber
    // matches SgSetAmber, green SgSuccess dark); saturated mockup
    // hues read as a foreign palette against the shell chrome.
    public static readonly IReadOnlyList<ColorOption> Colors =
    [
        new("amber", "#D99A4E"),
        new("teal", "#5E9C94"),
        new("green", "#7BC47F"),
        new("blue", "#7E97B5"),
        new("purple", "#9A8FBE"),
        new("red", "#DE7B6E"),
    ];

    public const string LockPathData =
        "M7,11 L7,8.2 C7,5.4 9.2,3.2 12,3.2 C14.8,3.2 17,5.4 17,8.2 L17,11 " +
        "M5.5,11 L18.5,11 L18.5,20.5 L5.5,20.5 Z M12,14.6 L12,17.2";

    public static string DefaultIconKey(DiaryDirectory directory) =>
        directory.Kind == DirectoryKind.Diary ? "book" : "folder";

    public static string DefaultColorKey(DiaryDirectory directory) =>
        directory.Kind == DirectoryKind.Diary ? "amber" : "blue";

    public static string ResolveIconKey(DiaryDirectory directory) =>
        Icons.Any(i => i.Key == directory.Icon) ? directory.Icon! : DefaultIconKey(directory);

    public static string ResolveColorKey(DiaryDirectory directory) =>
        Colors.Any(c => c.Key == directory.Color) ? directory.Color! : DefaultColorKey(directory);

    public static string IconPathData(string key) =>
        Icons.FirstOrDefault(i => i.Key == key)?.PathData ?? Icons[0].PathData;

    public static Geometry IconGeometry(string key) => Geometry.Parse(IconPathData(key));

    public static Geometry LockGeometry => Geometry.Parse(LockPathData);

    /// <summary>
    /// Tree expand/collapse chevron drawn as a 20x20 path (mockup
    /// chevron-fix A): the ⌄/› text glyphs render far narrower than
    /// their font size, which is what made the arrow look tiny next
    /// to the 42px tile even at 20px.
    /// </summary>
    public static Geometry ChevronGeometry(bool expanded) => Geometry.Parse(
        expanded ? "M4,7 L10,13 L16,7" : "M7,4 L13,10 L7,16");

    public static Color ColorValue(string key) =>
        Color.Parse(Colors.FirstOrDefault(c => c.Key == key)?.Hex ?? Colors[0].Hex);

    /// <summary>Icon stroke brush in the directory colour.</summary>
    public static IBrush IconBrush(string colorKey) => new SolidColorBrush(ColorValue(colorKey));

    /// <summary>42px tile background: the directory colour at low alpha.</summary>
    public static IBrush TileBrush(string colorKey)
    {
        var color = ColorValue(colorKey);
        return new SolidColorBrush(new Color(36, color.R, color.G, color.B));
    }

    /// <summary>
    /// Highest-risk grant wins the badge colour when several clients
    /// hold grants on one directory; a diary directory readable by
    /// anyone is always Warning.
    /// </summary>
    public static DirectoryBadgeKind BadgeKind(
        DiaryDirectory directory, IEnumerable<AiPermissionLevel> activeLevels)
    {
        var levels = activeLevels.Where(l => l != AiPermissionLevel.Off).ToList();
        if (levels.Count == 0)
        {
            return DirectoryBadgeKind.Off;
        }

        if (directory.Kind == DirectoryKind.Diary && levels.Any(l => l.CanRead()))
        {
            return DirectoryBadgeKind.Warning;
        }

        if (levels.Contains(AiPermissionLevel.ReadWrite))
        {
            return DirectoryBadgeKind.ReadWrite;
        }

        if (levels.Contains(AiPermissionLevel.Read))
        {
            return DirectoryBadgeKind.Read;
        }

        return DirectoryBadgeKind.WriteOnly;
    }
}
