using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The mobile 搜索 tab: keyword search with highlighted result cards.
/// Split out of MobileMainViewModel (architecture review item #1).
/// Opening a result is the editor session's job; the shell routes the
/// tapped card there.
/// </summary>
public sealed partial class MobileSearchViewModel : LocalizedViewModelBase
{
    private readonly IDiarySearchService _searchService;
    private readonly IDiaryEncryptionSession? _encryptionSession;
    private readonly DiarySearchIndexRebuildJob? _rebuildJob;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _hasSearched;

    [ObservableProperty]
    private string _searchStatusText = string.Empty;

    [ObservableProperty]
    private bool _isIndexRebuilding;

    public MobileSearchViewModel(
        IDiarySearchService searchService,
        IFuXLocalizer? localizer = null,
        IDiaryEncryptionSession? encryptionSession = null,
        DiarySearchIndexRebuildJob? rebuildJob = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _searchService = searchService;
        _encryptionSession = encryptionSession;
        _rebuildJob = rebuildJob;
        if (_encryptionSession is not null)
        {
            // 落锁即清内存明文 (§六.5): the result cards hold
            // decrypted snippets; on lock they are cleared and the
            // search must be re-run after unlock.
            _encryptionSession.StateChanged += (_, _) =>
            {
                if (!_encryptionSession.IsUnlocked)
                {
                    ClearForLock();
                }

                RefreshRebuildingFlag();
            };
        }

        if (_rebuildJob is not null)
        {
            _rebuildJob.ProgressChanged += (_, _) => RefreshRebuildingFlag();
        }

        RefreshRebuildingFlag();
    }

    public ObservableCollection<SearchResultViewModel> SearchResults { get; } = [];

    /// <summary>Lock cleanup (C2 R4/R5.4): results AND the keyword itself are cleared.</summary>
    public void ClearForLock()
    {
        SearchResults.Clear();
        SearchKeyword = string.Empty;
        HasSearched = false;
        SearchStatusText = string.Empty;
    }

    public bool HasSearchStatus => SearchStatusText.Length > 0;

    /// <summary>
    /// The 「索引重建中」 notice (Phase 3 B4, plan §六.3/L4): while
    /// unlocked with encryption on and the rebuild incomplete,
    /// content search of encrypted rows yields no results yet, and
    /// the search UI says so instead of looking broken.
    /// </summary>
    public string IndexRebuildingText => IsIndexRebuilding
        ? Localizer.GetString("Search.IndexRebuilding")
        : string.Empty;

    partial void OnSearchStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchStatus));
    }

    partial void OnIsIndexRebuildingChanged(bool value)
    {
        OnPropertyChanged(nameof(IndexRebuildingText));
    }

    private void RefreshRebuildingFlag()
    {
        // The flag is the job's state, not a live count: a completed
        // run means the index is whole; a run that never started (or
        // paused) while unlocked with encryption on means it is not.
        // The job publishes progress from its background thread, so
        // the flag update is posted to the UI context like the
        // encryption view-model does for bulk progress.
        var rebuilding = _encryptionSession is { HasEncryption: true, IsUnlocked: true }
            && _rebuildJob is not null
            && _rebuildJob.State != DiaryBulkJobState.Completed;
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => IsIndexRebuilding = rebuilding, null);
            return;
        }

        IsIndexRebuilding = rebuilding;
    }

    /// <summary>Runs the search for the current keyword (also called by the shell when returning from the editor).</summary>
    [RelayCommand]
    public async Task SearchAsync()
    {
        _encryptionSession?.Touch();
        var keyword = SearchKeyword.Trim();
        SearchResults.Clear();
        if (keyword.Length == 0)
        {
            HasSearched = false;
            SearchStatusText = string.Empty;
            return;
        }

        var results = await _searchService.SearchAsync(new DiarySearchQuery(keyword));
        foreach (var result in results)
        {
            SearchResults.Add(new SearchResultViewModel(result, keyword, Localizer));
        }

        HasSearched = true;
        SearchStatusText = results.Count == 0
            ? Localizer.GetString("Mobile.Search.None")
            : Localizer.GetFormatString("Mobile.Search.Count", results.Count);
        RefreshRebuildingFlag();
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(IndexRebuildingText));
        if (HasSearched && SearchKeyword.Trim().Length > 0)
        {
            _ = SearchAsync();
        }

        base.OnLanguageChanged();
    }
}
