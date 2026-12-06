using System.Collections.ObjectModel;
using System.Net;
using System.Text.RegularExpressions;
using Shiguang.Core.Entities;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One entry card in the mobile lists, modeled on eDiary's Android card
/// stream: title, snippet, date at the bottom-right and the mood / weather /
/// tag indicators along the bottom. Built either from a timeline projection
/// (diary tab) or from a full <see cref="DiaryEntry"/> (favorites tab).
/// </summary>
public sealed class MobileEntryCardViewModel
{
    private const int SnippetLength = 90;

    public MobileEntryCardViewModel(TimelineEntryViewModel entry, DateOnly date)
    {
        EntryId = entry.EntryId;
        Title = entry.Title;
        Snippet = entry.Snippet;
        MetaText = entry.MetaText;
        DateText = $"{date:yyyy-MM-dd}";
    }

    public MobileEntryCardViewModel(DiaryEntry entry)
    {
        EntryId = entry.Id;
        Title = string.IsNullOrWhiteSpace(entry.Title) ? "Untitled" : entry.Title;
        Snippet = BuildSnippet(entry.Content);
        DateText = $"{entry.DiaryDate:yyyy-MM-dd}";

        var indicators = new List<string>();
        if (entry.IsPinned)
        {
            indicators.Add("Pinned");
        }

        if (entry.IsFavorite)
        {
            indicators.Add("★ Favorite");
        }

        if (!string.IsNullOrWhiteSpace(entry.Mood))
        {
            indicators.Add(entry.Mood);
        }

        if (!string.IsNullOrWhiteSpace(entry.Weather))
        {
            indicators.Add(entry.Weather);
        }

        MetaText = string.Join(" · ", indicators);
    }

    public Guid EntryId { get; }

    public string Title { get; }

    public string Snippet { get; }

    public string MetaText { get; }

    public bool HasMeta => MetaText.Length > 0;

    public bool HasSnippet => Snippet.Length > 0;

    public string DateText { get; }

    private static string BuildSnippet(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        // Entry content is stored as HTML (older entries may be markdown);
        // strip tags, decode entities and collapse whitespace, mirroring the
        // timeline service's plain-text snippet.
        var text = Regex.Replace(content, "<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        var compact = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= SnippetLength ? compact : compact[..SnippetLength] + "…";
    }
}

/// <summary>One day group in the mobile diary stream: a date header plus its entry cards.</summary>
public sealed class MobileTimelineDayViewModel
{
    public MobileTimelineDayViewModel(TimelineDayViewModel day)
    {
        Date = day.Date;
        DateText = $"{day.Date:yyyy-MM-dd}";
        Entries = new ObservableCollection<MobileEntryCardViewModel>(
            day.Entries.Select(entry => new MobileEntryCardViewModel(entry, day.Date)));
    }

    public DateOnly Date { get; }

    public string DateText { get; }

    public ObservableCollection<MobileEntryCardViewModel> Entries { get; }
}
