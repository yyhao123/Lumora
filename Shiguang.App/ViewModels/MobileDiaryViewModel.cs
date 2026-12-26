using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The mobile 日记 tab: the month-grouped diary stream, the 目录 archive
/// segment (year → month index) and the 回顾 review segment (statistics +
/// on-this-day cards), plus the tag filter that can narrow the stream.
/// Split out of MobileMainViewModel (architecture review item #1); the
/// shell owns tab navigation and cross-feature coordination, this class
/// owns everything the diary tab displays.
/// </summary>
public sealed partial class MobileDiaryViewModel : LocalizedViewModelBase
{
    private readonly SemaphoreSlim _thumbnailSlots = new(2);
    private CancellationTokenSource _thumbnailLifetime = new();

    private const int StreamSegmentIndex = 0;
    private const int ArchiveSegmentIndex = 1;
    private const int ReviewSegmentIndex = 2;

    private readonly DiaryListViewModel _diaryList;
    private readonly TimelinePanelViewModel _timeline;
    private readonly StatisticsPanelViewModel _statistics;
    private readonly IDiaryRepository _diaryRepository;
    private readonly IAttachmentRepository _attachmentRepository;
    private readonly IDiaryTagRepository _tagRepository;
    private readonly IReaderRepository _readerRepository;
    private readonly IAttachmentStorageService? _attachmentStorageService;

    [ObservableProperty]
    private int _diarySegment;

    [ObservableProperty]
    private bool _isTagSheetOpen;

    public MobileDiaryViewModel(
        DiaryListViewModel diaryList,
        TimelinePanelViewModel timeline,
        StatisticsPanelViewModel statistics,
        IDiaryRepository diaryRepository,
        IAttachmentRepository attachmentRepository,
        IDiaryTagRepository tagRepository,
        IReaderRepository readerRepository,
        ISecureClipboardService clipboardService,
        IFuXLocalizer? localizer = null,
        IAttachmentStorageService? attachmentStorageService = null,
        DirectoriesViewModel? directories = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryList = diaryList;
        _timeline = timeline;
        _statistics = statistics;
        _diaryRepository = diaryRepository;
        _attachmentRepository = attachmentRepository;
        _tagRepository = tagRepository;
        _readerRepository = readerRepository;
        _attachmentStorageService = attachmentStorageService;
        Directories = directories;
        if (Directories is not null)
        {
            Directories.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DirectoriesViewModel.IsListPage))
                {
                    OnPropertyChanged(nameof(ShowArchiveSection));
                }
            };
        }

        ExcerptActions = new MobileExcerptActionsViewModel(readerRepository, clipboardService);
        ArchiveYears.CollectionChanged += (_, _) => NotifyArchiveYears();
    }

    /// <summary>
    /// The excerpt cards' long-press menu (excerpt-diary batch). It
    /// lives on the diary view-model because excerpt cards only exist
    /// in this stream; the shell wires its events (open detail /
    /// refresh / toast) once at construction.
    /// </summary>
    public MobileExcerptActionsViewModel ExcerptActions { get; }

    /// <summary>Diary tab stream: month groups (newest month first) of day groups of entry cards.</summary>
    public ObservableCollection<MobileTimelineMonthViewModel> DiaryMonths { get; } = [];

    /// <summary>
    /// 我的目录 + AI 授权 (phase 1+2), shown at the top of the 目录
    /// segment above the year/month archive. Null in fixtures that do
    /// not wire it; the segment then shows the archive only.
    /// </summary>
    public DirectoriesViewModel? Directories { get; }

    public bool HasDirectories => Directories is not null;

    /// <summary>
    /// The year/month archive sits under 我的目录 on the list page
    /// only; entries/editor/AI-permission sub-pages replace the
    /// whole segment (mockup screens 1-3 are separate pages).
    /// </summary>
    public bool ShowArchiveSection => Directories is null || Directories.IsListPage;

    /// <summary>目录 segment: year groups with month rows (count per month).</summary>
    public ObservableCollection<MobileArchiveYearViewModel> ArchiveYears { get; } = [];

    /// <summary>回顾 segment: full cards for the "on this day" memories, built from Statistics data.</summary>
    public ObservableCollection<MobileEntryCardViewModel> ReviewCards { get; } = [];

    /// <summary>Rows of the tag filter bottom sheet; the first row （全部） clears the filter.</summary>
    public ObservableCollection<TagItemViewModel> TagOptions { get; } = [];

    /// <summary>Raised when the diary stream should scroll the group of a month into view (archive jump).</summary>
    public event EventHandler<DateOnly>? ScrollToMonthRequested;

    public bool HasNoDiaryMonths => DiaryMonths.Count == 0;

    public bool HasNoArchiveYears => ArchiveYears.Count == 0;

    /// <summary>Archive years shown before the 更早年份 fold: the two most recent.</summary>
    private const int ArchiveVisibleYearCount = 2;

    [ObservableProperty]
    private bool _isEarlierYearsOpen;

    public bool HasEarlierYears => ArchiveYears.Count > ArchiveVisibleYearCount;

    public IReadOnlyList<MobileArchiveYearViewModel> VisibleArchiveYears =>
        IsEarlierYearsOpen
            ? ArchiveYears
            : ArchiveYears.Take(ArchiveVisibleYearCount).ToList();

    public string EarlierYearsText => LocalizationService.Instance.GetString(
        IsEarlierYearsOpen ? "Dir.ArchiveEarlierClose" : "Dir.ArchiveEarlierOpen");

    partial void OnIsEarlierYearsOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(VisibleArchiveYears));
        OnPropertyChanged(nameof(EarlierYearsText));
    }

    [RelayCommand]
    private void ToggleEarlierYears() => IsEarlierYearsOpen = !IsEarlierYearsOpen;

    private void NotifyArchiveYears()
    {
        OnPropertyChanged(nameof(HasNoArchiveYears));
        OnPropertyChanged(nameof(HasEarlierYears));
        OnPropertyChanged(nameof(VisibleArchiveYears));
    }

    public bool HasNoReviewCards => ReviewCards.Count == 0;

    /// <summary>
    /// Lock cleanup (C2 R4): month/archive/review cards, excerpt
    /// cards inside the stream, tag options and the timeline behind
    /// the stream all leave memory — the login page is not a mere
    /// cover over plaintext.
    /// </summary>
    public void ClearForLock()
    {
        var previous = Interlocked.Exchange(ref _thumbnailLifetime, new CancellationTokenSource());
        previous.Cancel();
        previous.Dispose();
        DiaryMonths.Clear();
        ArchiveYears.Clear();
        IsEarlierYearsOpen = false;
        Directories?.ClearForLock();
        ReviewCards.Clear();
        TagOptions.Clear();
        IsTagSheetOpen = false;
        _timeline.ClearForLock();
        _diaryList.ClearForLock();
        OnPropertyChanged(nameof(HasNoDiaryMonths));
        NotifyArchiveYears();
        OnPropertyChanged(nameof(HasNoReviewCards));
    }

    // ---- Segments （日记 / 目录 / 回顾） ----

    public bool IsStreamSegment => DiarySegment == StreamSegmentIndex;

    public bool IsArchiveSegment => DiarySegment == ArchiveSegmentIndex;

    public bool IsReviewSegment => DiarySegment == ReviewSegmentIndex;

    public FontWeight StreamSegmentWeight => IsStreamSegment ? FontWeight.Bold : FontWeight.Normal;

    public FontWeight ArchiveSegmentWeight => IsArchiveSegment ? FontWeight.Bold : FontWeight.Normal;

    public FontWeight ReviewSegmentWeight => IsReviewSegment ? FontWeight.Bold : FontWeight.Normal;

    partial void OnDiarySegmentChanged(int value)
    {
        OnPropertyChanged(nameof(IsStreamSegment));
        OnPropertyChanged(nameof(IsArchiveSegment));
        OnPropertyChanged(nameof(IsReviewSegment));
        OnPropertyChanged(nameof(StreamSegmentWeight));
        OnPropertyChanged(nameof(ArchiveSegmentWeight));
        OnPropertyChanged(nameof(ReviewSegmentWeight));
    }

    /// <summary>Switches to the stream segment without reloading it (the shell's 回到今天).</summary>
    public void GoToStreamSegment()
    {
        DiarySegment = StreamSegmentIndex;
    }

    [RelayCommand]
    private async Task ShowStreamSegmentAsync()
    {
        DiarySegment = StreamSegmentIndex;
        await RefreshDiaryAsync();
    }

    [RelayCommand]
    private async Task ShowArchiveSegmentAsync()
    {
        DiarySegment = ArchiveSegmentIndex;
        await LoadArchiveAsync();
    }

    /// <summary>Switches to the 回顾 segment and loads it (the 我的 tab's 统计 › jump lands here).</summary>
    public async Task GoToReviewSegmentAsync()
    {
        DiarySegment = ReviewSegmentIndex;
        await LoadReviewAsync();
    }

    /// <summary>
    /// Returning to the 目录 segment from another tab (e.g. after
    /// configuring the AI channel under 我的）: the segment was
    /// already selected, so ShowArchiveSegment never re-ran and
    /// the built-in AI card kept its stale 未配置 state. Refresh
    /// just that state; no full directory reload.
    /// </summary>
    public async Task RefreshDirectoryBuiltinStateAsync()
    {
        if (IsArchiveSegment && Directories is not null)
        {
            await Directories.RefreshBuiltinConfigurationAsync();
        }
    }

    [RelayCommand]
    private async Task ShowReviewSegmentAsync()
    {
        await GoToReviewSegmentAsync();
    }

    // ---- Diary stream ----

    /// <summary>One metadata read of the diary-kind library, shared by every surface in an unlock refresh.</summary>
    public Task<IReadOnlyList<DiaryEntry>> FetchSnapshotAsync() =>
        _diaryRepository.ListDiaryEntryMetadataAsync();

    public async Task RefreshDiaryAsync(IReadOnlyList<DiaryEntry>? snapshot = null)
    {
        List<MobileTimelineDayViewModel> days;
        if (TagFilterId is { } tagId)
        {
            // Tag-filtered stream: the timeline service has no filter, so go
            // through the diary list's filter pipeline (same DiaryListFilter
            // the desktop panels use) and regroup its entries by date.
            await _diaryList.ApplyFilterAsync(new DiaryListFilter(TagId: tagId));
            days = _diaryList.Entries
                .GroupBy(entry => entry.DiaryDate)
                .OrderByDescending(group => group.Key)
                .Select(group => new MobileTimelineDayViewModel(
                    group.Key,
                    group.OrderByDescending(entry => entry.UpdatedAt)
                        .Select(entry => new MobileEntryCardViewModel(entry))))
                .ToList();
        }
        else
        {
            await _timeline.LoadAsync(snapshot);
            days = _timeline.Days.Select(day => new MobileTimelineDayViewModel(day)).ToList();

            // Excerpt-diary batch: saved excerpts （书摘） join the
            // stream on their creation day, interleaved by time.
            // Excerpts stay their own entity — the merge is a pure
            // presentation-layer fold (DiaryStreamMerger), statistics
            // and the archive keep counting diary entries only, and
            // the tag-filtered stream above never sees excerpts
            // (excerpts have no tags).
            try
            {
                var excerpts = await _readerRepository.ListAllExcerptsAsync();
                days = DiaryStreamMerger.Merge(days, excerpts);
            }
            catch (Exception ex)
            {
                // A reader-store failure must not blank the diary
                // stream: the diary days stand on their own.
                CrashLog.WriteCrash("MobileDiaryViewModel.RefreshDiaryAsync excerpts", ex);
            }
        }

        DiaryMonths.Clear();
        foreach (var month in GroupDaysIntoMonths(days))
        {
            DiaryMonths.Add(month);
        }

        OnPropertyChanged(nameof(HasNoDiaryMonths));
    }

    /// <summary>Groups newest-first day groups into newest-first month groups.</summary>
    public static List<MobileTimelineMonthViewModel> GroupDaysIntoMonths(List<MobileTimelineDayViewModel> days)
    {
        return days
            .GroupBy(day => (day.Date.Year, day.Date.Month))
            .OrderByDescending(group => group.Key.Year)
            .ThenByDescending(group => group.Key.Month)
            .Select(group => new MobileTimelineMonthViewModel(group.Key.Year, group.Key.Month, group))
            .ToList();
    }

    /// <summary>
    /// Hydrates one card's snippet when it reaches the viewport
    /// (unlock-performance fix): entries past the first screen arrive
    /// metadata-only, so exactly one body is decrypted per card the
    /// user actually scrolls to — never the whole library on unlock.
    /// </summary>
    internal async Task LoadCardSnippetAsync(MobileEntryCardViewModel card)
    {
        if (!card.NeedsSnippet || card.SnippetRequested)
        {
            return;
        }

        card.SnippetRequested = true;
        var token = _thumbnailLifetime.Token;
        try
        {
            var entry = await _diaryRepository.GetByIdAsync(card.EntryId, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (entry is null)
            {
                card.MarkSnippetUnavailable();
            }
            else
            {
                card.ApplyHydratedEntry(entry);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Locked while loading: plaintext stays out of memory.
        }
        catch (Exception ex)
        {
            card.MarkSnippetUnavailable();
            CrashLog.WriteCrash("MobileDiaryViewModel.LoadCardSnippetAsync", ex);
        }
    }

    // The timeline virtualizes months, so even one realized month can contain
    // hundreds of cards. Query and decode only cards reaching the viewport.
    internal async Task LoadCardThumbnailsAsync(MobileEntryCardViewModel card)
    {
        if (card.ThumbnailsRequested)
        {
            return;
        }

        card.ThumbnailsRequested = true;
        var token = _thumbnailLifetime.Token;
        var images = new List<Bitmap>(3);
        try
        {
            await _thumbnailSlots.WaitAsync(token);
            try
            {
                // SQLite and bitmap decoding can both complete synchronously.
                await Task.Run(() => ReadThumbnailsAsync(card.EntryId, images, token), token);
            }
            finally
            {
                _thumbnailSlots.Release();
            }

            token.ThrowIfCancellationRequested();
            if (images.Count > 0)
            {
                card.Thumbnails = images;
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The book was locked while this card was loading.
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileDiaryViewModel.LoadCardThumbnailsAsync", ex);
        }

        foreach (var image in images)
        {
            image.Dispose();
        }
    }

    private async Task ReadThumbnailsAsync(Guid entryId, List<Bitmap> images, CancellationToken token)
    {
        var attachments = await _attachmentRepository.ListByEntryAsync(entryId, token);
        foreach (var attachment in attachments
            .Where(item => item.ContentType.StartsWith("image", StringComparison.OrdinalIgnoreCase))
            .Take(3))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var stream = _attachmentStorageService is not null
                    ? await _attachmentStorageService.OpenReadAsync(attachment, token)
                    : File.OpenRead(attachment.LocalPath);
                images.Add(Bitmap.DecodeToWidth(stream, 240));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CrashLog.Step($"Mobile thumbnail skip '{attachment.LocalPath}': {ex.Message}");
            }
        }
    }

    // ---- 目录 segment (archive: year → month with counts) ----

    private async Task LoadArchiveAsync(IReadOnlyList<DiaryEntry>? snapshot = null)
    {
        try
        {
            // Same grouping the desktop archive service performs, computed
            // straight from the repository list: cheaper than pulling the
            // full year/month/day/entry node tree for a month index.
            if (Directories is not null)
            {
                await Directories.UnlockReloadAsync();
            }

            // Year/month counts only — metadata, zero body decryption.
            var entries = snapshot ?? await _diaryRepository.ListDiaryEntryMetadataAsync();
            ArchiveYears.Clear();
            foreach (var yearGroup in entries.GroupBy(entry => entry.DiaryDate.Year).OrderByDescending(group => group.Key))
            {
                var months = yearGroup
                    .GroupBy(entry => entry.DiaryDate.Month)
                    .OrderByDescending(group => group.Key)
                    .Select(group => new MobileArchiveMonthViewModel(yearGroup.Key, group.Key, group.Count()));
                ArchiveYears.Add(new MobileArchiveYearViewModel(yearGroup.Key, months));
            }

            NotifyArchiveYears();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileDiaryViewModel.LoadArchiveAsync", ex);
        }
    }

    /// <summary>目录 month tap: jump back to the stream, positioned at that month.</summary>
    [RelayCommand]
    private async Task OpenArchiveMonthAsync(MobileArchiveMonthViewModel? month)
    {
        if (month is null)
        {
            return;
        }

        DiarySegment = StreamSegmentIndex;
        if (TagFilterId is not null)
        {
            TagFilterId = null;
            TagFilterName = string.Empty;
        }

        await RefreshDiaryAsync();
        ScrollToMonthRequested?.Invoke(this, month.MonthStart);
    }

    // ---- 回顾 segment (on this day + statistics) ----

    public async Task LoadReviewAsync()
    {
        try
        {
            await _statistics.LoadAsync();
            var cards = new List<MobileEntryCardViewModel>();
            foreach (var item in _statistics.OnThisDayItems)
            {
                var entry = await _diaryRepository.GetByIdAsync(item.EntryId);
                if (entry is not null)
                {
                    cards.Add(new MobileEntryCardViewModel(entry));
                }
            }

            ReviewCards.Clear();
            foreach (var card in cards)
            {
                ReviewCards.Add(card);
            }

            OnPropertyChanged(nameof(HasNoReviewCards));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileDiaryViewModel.LoadReviewAsync", ex);
        }
    }

    // ---- Tag filter (top-bar tag icon → bottom sheet → filtered stream) ----

    private Guid? _tagFilterId;

    private string _tagFilterName = string.Empty;

    public Guid? TagFilterId
    {
        get => _tagFilterId;
        private set
        {
            if (SetProperty(ref _tagFilterId, value))
            {
                OnPropertyChanged(nameof(HasTagFilter));
                OnPropertyChanged(nameof(TagFilterText));
            }
        }
    }

    public string TagFilterName
    {
        get => _tagFilterName;
        private set
        {
            if (SetProperty(ref _tagFilterName, value))
            {
                OnPropertyChanged(nameof(TagFilterText));
            }
        }
    }

    public bool HasTagFilter => TagFilterId is not null;

    public string TagFilterText => Localizer.GetFormatString("Mobile.Diary.TagFilter", TagFilterName);

    /// <summary>Drops the tag filter without refreshing (callers refresh as part of their own flow).</summary>
    public void ClearTagFilter()
    {
        TagFilterId = null;
        TagFilterName = string.Empty;
    }

    [RelayCommand]
    private async Task OpenTagSheetAsync()
    {
        try
        {
            var tags = await _tagRepository.ListAsync();
            TagOptions.Clear();
            // Guid.Empty row = 全部 (clear filter), mirroring the desktop tag panel's "All entries" row.
            TagOptions.Add(new TagItemViewModel(new DiaryTag
            {
                Name = Localizer.GetString("Mobile.Diary.AllTags"),
                EntryCount = tags.Sum(tag => tag.EntryCount),
            }));
            foreach (var tag in tags)
            {
                TagOptions.Add(new TagItemViewModel(tag));
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileDiaryViewModel.OpenTagSheetAsync", ex);
        }

        IsTagSheetOpen = true;
    }

    [RelayCommand]
    private void CloseTagSheet()
    {
        IsTagSheetOpen = false;
    }

    [RelayCommand]
    private async Task SelectTagAsync(TagItemViewModel? tag)
    {
        IsTagSheetOpen = false;
        if (tag is null)
        {
            return;
        }

        if (tag.Id == Guid.Empty)
        {
            TagFilterId = null;
            TagFilterName = string.Empty;
        }
        else
        {
            TagFilterId = tag.Id;
            TagFilterName = tag.Name;
        }

        DiarySegment = StreamSegmentIndex;
        await RefreshDiaryAsync();
    }

    [RelayCommand]
    private async Task ClearTagFilterAsync()
    {
        TagFilterId = null;
        TagFilterName = string.Empty;
        await RefreshDiaryAsync();
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(TagFilterText));
        _ = RefreshDiaryAsync();
        if (DiarySegment == ReviewSegmentIndex)
        {
            _ = LoadReviewAsync();
        }

        if (IsTagSheetOpen)
        {
            _ = OpenTagSheetAsync();
        }

        base.OnLanguageChanged();
    }
}
