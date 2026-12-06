using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed class TimelineEntryViewModel
{
    public TimelineEntryViewModel(DiaryTimelineEntry entry)
    {
        EntryId = entry.EntryId;
        Title = string.IsNullOrWhiteSpace(entry.Title) ? "Untitled" : entry.Title;
        Snippet = entry.Snippet;
        IsPinned = entry.IsPinned;
        IsFavorite = entry.IsFavorite;
        UpdatedAt = entry.UpdatedAt;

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

        indicators.AddRange(entry.TagNames.Select(name => $"#{name}"));
        MetaText = string.Join(" · ", indicators);
    }

    public Guid EntryId { get; }

    public bool IsPinned { get; }

    public bool IsFavorite { get; }

    /// <summary>Last-edit timestamp from the projection; the mobile card footer shows its local time.</summary>
    public DateTimeOffset UpdatedAt { get; }

    public string Title { get; }

    public string Snippet { get; }

    public string MetaText { get; }

    public bool HasMeta => MetaText.Length > 0;
}

public sealed class TimelineDayViewModel
{
    public TimelineDayViewModel(DiaryTimelineDay day)
    {
        Date = day.Date;
        Entries = new ObservableCollection<TimelineEntryViewModel>(day.Entries.Select(entry => new TimelineEntryViewModel(entry)));
    }

    public DateOnly Date { get; }

    public string DateText => $"{Date:yyyy-MM-dd}";

    public ObservableCollection<TimelineEntryViewModel> Entries { get; }
}

/// <summary>
/// Timeline mode of the archive panel: entries grouped by diary date,
/// newest first. Clicking an entry asks the shell to open it.
/// </summary>
public sealed partial class TimelinePanelViewModel : ViewModelBase
{
    private readonly IDiaryTimelineService _timelineService;

    public TimelinePanelViewModel(IDiaryTimelineService timelineService)
    {
        _timelineService = timelineService;
    }

    public ObservableCollection<TimelineDayViewModel> Days { get; } = [];

    public event EventHandler<Guid>? EntryOpenRequested;

    public async Task LoadAsync()
    {
        var days = await _timelineService.GetTimelineAsync();
        Days.Clear();
        foreach (var day in days)
        {
            Days.Add(new TimelineDayViewModel(day));
        }
    }

    [RelayCommand]
    private void OpenEntry(TimelineEntryViewModel? entry)
    {
        if (entry is not null)
        {
            EntryOpenRequested?.Invoke(this, entry.EntryId);
        }
    }
}
