namespace Shiguang.Core.Entries;

/// <summary>Preset mood values offered by the editor's mood picker (stored verbatim on the entry).</summary>
public static class DiaryMoods
{
    private static readonly (string Stored, string Key)[] Known =
    [
        ("开心", "Diary.Mood.Happy"),
        ("平静", "Diary.Mood.Calm"),
        ("难过", "Diary.Mood.Sad"),
        ("疲惫", "Diary.Mood.Tired"),
        ("兴奋", "Diary.Mood.Excited"),
        ("焦虑", "Diary.Mood.Anxious"),
    ];

    public static IReadOnlyList<string> All { get; } = Known.Select(item => item.Stored).ToArray();

    /// <summary>Resource key for a stored preset, or null when the entry has a custom value.</summary>
    public static string? ResourceKey(string? stored) => Lookup(Known, stored);

    private static string? Lookup((string Stored, string Key)[] known, string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        foreach (var (value, key) in known)
        {
            if (value == stored)
            {
                return key;
            }
        }

        return null;
    }
}

/// <summary>Preset weather values offered by the editor's weather picker (stored verbatim on the entry).</summary>
public static class DiaryWeathers
{
    private static readonly (string Stored, string Key)[] Known =
    [
        ("晴", "Diary.Weather.Sunny"),
        ("多云", "Diary.Weather.Cloudy"),
        ("阴", "Diary.Weather.Overcast"),
        ("雨", "Diary.Weather.Rain"),
        ("雪", "Diary.Weather.Snow"),
        ("风", "Diary.Weather.Wind"),
    ];

    public static IReadOnlyList<string> All { get; } = Known.Select(item => item.Stored).ToArray();

    /// <summary>Resource key for a stored preset, or null when the entry has a custom value.</summary>
    public static string? ResourceKey(string? stored) => Lookup(Known, stored);

    private static string? Lookup((string Stored, string Key)[] known, string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        foreach (var (value, key) in known)
        {
            if (value == stored)
            {
                return key;
            }
        }

        return null;
    }
}
