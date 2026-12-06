using Shiguang.Core.Entries;

namespace Shiguang.App.ViewModels;

/// <summary>One run of snippet text; matched runs are highlighted.</summary>
public sealed class SnippetSegmentViewModel
{
    public SnippetSegmentViewModel(string text, bool isHighlight)
    {
        Text = text;
        IsHighlight = isHighlight;
    }

    public string Text { get; }

    public bool IsHighlight { get; }

    public string Foreground => IsHighlight ? "#F59E0B" : "#C9CDCF";

    public string FontWeight => IsHighlight ? "Bold" : "Normal";
}

/// <summary>
/// A search result row: title/date header plus the snippet split into
/// highlighted segments around every keyword occurrence.
/// </summary>
public sealed class SearchResultViewModel
{
    public SearchResultViewModel(DiarySearchResult result, string keyword)
    {
        EntryId = result.EntryId;
        Title = string.IsNullOrWhiteSpace(result.Title) ? "Untitled" : result.Title;
        DateText = $"{result.DiaryDate:yyyy-MM-dd}";
        MoodText = result.Mood ?? string.Empty;
        Segments = BuildSegments(result.Preview, keyword);
    }

    public Guid EntryId { get; }

    public string Title { get; }

    public string DateText { get; }

    public string MoodText { get; }

    public bool HasMood => MoodText.Length > 0;

    public IReadOnlyList<SnippetSegmentViewModel> Segments { get; }

    private static IReadOnlyList<SnippetSegmentViewModel> BuildSegments(string preview, string keyword)
    {
        if (string.IsNullOrEmpty(preview))
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(keyword))
        {
            return [new SnippetSegmentViewModel(preview, false)];
        }

        var segments = new List<SnippetSegmentViewModel>();
        var position = 0;
        while (position < preview.Length)
        {
            var index = preview.IndexOf(keyword, position, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                segments.Add(new SnippetSegmentViewModel(preview[position..], false));
                break;
            }

            if (index > position)
            {
                segments.Add(new SnippetSegmentViewModel(preview[position..index], false));
            }

            segments.Add(new SnippetSegmentViewModel(preview.Substring(index, keyword.Length), true));
            position = index + keyword.Length;
        }

        return segments;
    }
}
