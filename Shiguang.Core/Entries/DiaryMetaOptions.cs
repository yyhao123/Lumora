namespace Shiguang.Core.Entries;

/// <summary>Preset mood values offered by the editor's mood picker (stored verbatim on the entry).</summary>
public static class DiaryMoods
{
    public static IReadOnlyList<string> All { get; } = ["开心", "平静", "难过", "疲惫", "兴奋", "焦虑"];
}

/// <summary>Preset weather values offered by the editor's weather picker (stored verbatim on the entry).</summary>
public static class DiaryWeathers
{
    public static IReadOnlyList<string> All { get; } = ["晴", "多云", "阴", "雨", "雪", "风"];
}
