using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed class TimelineEntryViewModel : ViewModelBase
{
    private string _snippet;

    public TimelineEntryViewModel(DiaryTimelineEntry entry, IFuXLocalizer localizer)
    {
        EntryId = entry.EntryId;
        DirectoryId = entry.DirectoryId;
        Title = UiFormat.Title(localizer, entry.Title);
        _snippet = entry.Snippet;
        NeedsSnippet = entry.NeedsSnippet;
        IsPinned = entry.IsPinned;
        IsFavorite = entry.IsFavorite;
        UpdatedAt = entry.UpdatedAt;

        var indicators = new List<string>();
        if (entry.IsPinned)
        {
            indicators.Add(localizer.GetString("Diary.Pinned"));
        }

        if (entry.IsFavorite)
        {
            indicators.Add(localizer.GetString("Diary.Favorite"));
        }

        if (!string.IsNullOrWhiteSpace(entry.Mood))
        {
            indicators.Add(UiFormat.Mood(localizer, entry.Mood));
        }

        if (!string.IsNullOrWhiteSpace(entry.Weather))
        {
            indicators.Add(UiFormat.Weather(localizer, entry.Weather));
        }

        indicators.AddRange(entry.TagNames.Select(name => $"#{name}"));
        MetaText = string.Join(" · ", indicators);
    }

    public Guid EntryId { get; }

    public Guid DirectoryId { get; }

    /// <summary>Knowledge-directory badge (desktop 「只看日记」 off); empty otherwise.</summary>
    public string DirectoryBadgeText { get; private set; } = string.Empty;

    public bool HasDirectoryBadge => DirectoryBadgeText.Length > 0;

    internal void ApplyDirectoryBadge(string badgeText)
    {
        DirectoryBadgeText = badgeText;
        OnPropertyChanged(nameof(DirectoryBadgeText));
        OnPropertyChanged(nameof(HasDirectoryBadge));
    }

    public bool IsPinned { get; }

    public bool IsFavorite { get; }

    /// <summary>Last-edit timestamp from the projection; the mobile card footer shows its local time.</summary>
    public DateTimeOffset UpdatedAt { get; }

    public string Title { get; }

    /// <summary>
    /// Body snippet. Entries beyond the first screen arrive without
    /// one (their bodies were never decrypted for the list read) and
    /// are hydrated in background batches after the panel loads; the
    /// final text is identical to the old eager snippet.
    /// </summary>
    public string Snippet
    {
        get => _snippet;
        private set
        {
            if (SetProperty(ref _snippet, value))
            {
                OnPropertyChanged(nameof(HasSnippet));
            }
        }
    }

    public bool HasSnippet => Snippet.Length > 0;

    /// <summary>True until the snippet has been hydrated.</summary>
    public bool NeedsSnippet { get; private set; }

    internal void ApplySnippet(string snippet)
    {
        NeedsSnippet = false;
        Snippet = snippet;
    }

    public string MetaText { get; }

    public bool HasMeta => MetaText.Length > 0;
}

public sealed class TimelineDayViewModel
{
    public TimelineDayViewModel(DiaryTimelineDay day, IFuXLocalizer localizer)
    {
        Date = day.Date;
        DateText = UiFormat.Date(localizer, day.Date);
        Entries = new ObservableCollection<TimelineEntryViewModel>(
            day.Entries.Select(entry => new TimelineEntryViewModel(entry, localizer)));
    }

    public DateOnly Date { get; }

    public string DateText { get; }

    public ObservableCollection<TimelineEntryViewModel> Entries { get; }
}

/// <summary>
/// Timeline mode of the archive panel: entries grouped by diary date,
/// newest first. Clicking an entry asks the shell to open it.
/// </summary>
public sealed partial class TimelinePanelViewModel : LocalizedViewModelBase
{
    private readonly IDiaryTimelineService _timelineService;

    public TimelinePanelViewModel(IDiaryTimelineService timelineService, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _timelineService = timelineService;
    }

    public ObservableCollection<TimelineDayViewModel> Days { get; } = [];

    private int _loadGeneration;

    /// <summary>Lock cleanup (C2 R4): timeline titles/snippets leave memory.</summary>
    public void ClearForLock()
    {
        // Invalidate any in-flight background snippet hydration: its
        // decrypted snippets must not land after the lock.
        _loadGeneration++;
        Days.Clear();
    }

    public event EventHandler<Guid>? EntryOpenRequested;

    public async Task LoadAsync(
        IReadOnlyList<DiaryEntry>? snapshot = null,
        Func<Guid, string?>? directoryBadgeResolver = null)
    {
        var generation = ++_loadGeneration;
        var days = await _timelineService.GetTimelineAsync(snapshot);
        Days.Clear();
        foreach (var day in days)
        {
            Days.Add(new TimelineDayViewModel(day, Localizer));
        }

        if (directoryBadgeResolver is not null)
        {
            foreach (var entry in Days.SelectMany(day => day.Entries))
            {
                entry.ApplyDirectoryBadge(
                    directoryBadgeResolver(entry.DirectoryId) ?? string.Empty);
            }
        }

        // Entries past the first screen carry no snippet yet (bodies
        // were not decrypted for the list read). Hydrate them in
        // background batches so scrolling the panel finds the same
        // text the eager build produced, without blocking unlock.
        var pending = Days
            .SelectMany(day => day.Entries)
            .Where(entry => entry.NeedsSnippet)
            .ToList();
        if (pending.Count > 0)
        {
            _ = HydrateSnippetsAsync(pending, generation);
        }
    }

    private async Task HydrateSnippetsAsync(
        IReadOnlyList<TimelineEntryViewModel> pending, int generation)
    {
        const int batchSize = 100;
        try
        {
            for (var offset = 0; offset < pending.Count; offset += batchSize)
            {
                if (generation != _loadGeneration)
                {
                    return;
                }

                var batch = pending.Skip(offset).Take(batchSize).ToList();
                var snippets = await _timelineService.HydrateSnippetsAsync(
                    batch.Select(entry => entry.EntryId).ToArray());
                if (generation != _loadGeneration)
                {
                    return;
                }

                foreach (var entry in batch)
                {
                    entry.ApplySnippet(
                        snippets.TryGetValue(entry.EntryId, out var snippet) ? snippet : string.Empty);
                }

                await Task.Yield();
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("TimelinePanelViewModel.HydrateSnippetsAsync", ex);
        }
    }

    protected override void OnLanguageChanged()
    {
        _ = LoadAsync();
        base.OnLanguageChanged();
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
