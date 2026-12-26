using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

public sealed partial class DiaryListViewModel : LocalizedViewModelBase
{
    private enum ListMode
    {
        All,
        Date,
        Filter,
        Directory
    }

    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiaryEncryptionSession? _encryptionSession;
    private readonly IDirectoryRepository? _directoryRepository;
    private Guid? _directoryId;
    private bool _suppressEntrySelected;
    private ListMode _mode = ListMode.All;
    private DiaryListFilter? _activeFilter;

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private DiaryEntry? _selectedEntry;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private DateOnly _currentDate = DateOnly.FromDateTime(DateTime.Now);

    /// <summary>
    /// True when a create was refused because the book is locked.
    /// Shells gate BEFORE calling create (C2 R1.2: typed intent with
    /// captured parameters); this stays as the defensive signal for
    /// any caller that did not. Cleared on the next create attempt.
    /// </summary>
    [ObservableProperty]
    private bool _createRequiresUnlock;

    public DiaryListViewModel(
        IDiaryRepository diaryRepository,
        IFuXLocalizer? localizer = null,
        IDiaryEncryptionSession? encryptionSession = null,
        IDirectoryRepository? directoryRepository = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository;
        _encryptionSession = encryptionSession;
        _directoryRepository = directoryRepository;
        if (_encryptionSession is not null)
        {
            // 落锁即清内存明文 (§六.5; C2 R4): the list holds decrypted
            // entries in memory; on lock they leave entirely — the
            // whole-book login page (D1) replaces the old placeholder
            // list, titles included. The shells refresh the list
            // after an explicit unlock signal.
            _encryptionSession.StateChanged += (_, _) => PostToUiThread(() =>
            {
                if (!_encryptionSession.IsUnlocked && _encryptionSession.HasEncryption)
                {
                    ClearForLock();
                }
            });
        }
    }

    public ObservableCollection<DiaryEntry> Entries { get; } = [];

    /// <summary>Lock cleanup (C2 R4): entries and selection leave memory.</summary>
    public void ClearForLock()
    {
        Entries.Clear();
        _suppressEntrySelected = true;
        SelectedEntry = null;
        _suppressEntrySelected = false;
    }

    public event EventHandler<DiaryEntry?>? EntrySelected;

    public event EventHandler? EntryDeleted;

    public event EventHandler? EntryCreated;

    /// <summary>The structured filter behind the current list, when in filter mode.</summary>
    public DiaryListFilter? ActiveFilter => _activeFilter;

    /// <summary>
    /// 「只看日记」 scope for the all / by-date / filtered loads.
    /// Default true — the mobile shell never touches this, so its
    /// list stays diary-kind only exactly as before. The desktop
    /// shell flips it from its persisted switch; off mixes
    /// knowledge-directory entries into the list. Directory loads
    /// (<see cref="LoadDirectoryAsync"/>) ignore it: opening a
    /// directory always shows that directory.
    /// </summary>
    public bool DiaryOnly { get; set; } = true;

    private Task<IReadOnlyList<DiaryEntry>> ListScopedMetadataAsync() =>
        DiaryOnly
            ? _diaryRepository.ListDiaryEntryMetadataAsync()
            : _diaryRepository.ListMetadataAsync();

    public async Task LoadAsync(Guid? selectedEntryId = null)
    {
        _mode = ListMode.All;
        _activeFilter = null;
        IsBusy = true;
        try
        {
            // Metadata only (unlock-performance fix): the list renders
            // title/date/markers; the body is hydrated by id when an
            // entry is opened. Decrypting every body here made unlock
            // wait grow with library size.
            var entries = await ListScopedMetadataAsync();
            ReplaceEntries(entries, selectedEntryId);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task LoadByDateAsync(DateOnly date, Guid? selectedEntryId = null)
    {
        _mode = ListMode.Date;
        _activeFilter = new DiaryListFilter(Date: date);
        CurrentDate = date;
        IsBusy = true;
        try
        {
            var all = await ListScopedMetadataAsync();
            var entries = all.Where(entry => entry.DiaryDate == date).ToList();
            ReplaceEntries(entries, selectedEntryId);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Desktop directory detail: the list column lists one user
    /// directory's entries (knowledge directories included — this is
    /// the one list surface that shows them on desktop). Refresh
    /// stays in the directory until another load replaces the mode.
    /// </summary>
    public async Task LoadDirectoryAsync(Guid directoryId, Guid? selectedEntryId = null)
    {
        _mode = ListMode.Directory;
        _activeFilter = null;
        _directoryId = directoryId;
        IsBusy = true;
        try
        {
            var entries = _directoryRepository is not null
                ? await _directoryRepository.ListEntryMetadataAsync(directoryId)
                : (await _diaryRepository.ListMetadataAsync())
                    .Where(entry => entry.DirectoryId == directoryId)
                    .ToList();
            ReplaceEntries(entries, selectedEntryId);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>The directory the list is browsing, when in directory mode.</summary>
    public Guid? CurrentDirectoryId => _mode == ListMode.Directory ? _directoryId : null;

    public async Task ApplyFilterAsync(DiaryListFilter filter, Guid? selectedEntryId = null)
    {
        ArgumentNullException.ThrowIfNull(filter);
        _mode = ListMode.Filter;
        _activeFilter = filter;
        IsBusy = true;
        try
        {
            var entries = await _diaryRepository.ListFilteredMetadataAsync(filter);
            if (DiaryOnly)
            {
                // The filtered query spans every directory; the
                // diary-only scope intersects it with the diary-kind
                // metadata ids (unknown-directory rows stay visible,
                // same rule as ListDiaryEntryMetadataAsync).
                var diaryIds = (await _diaryRepository
                        .ListDiaryEntryMetadataAsync())
                    .Select(entry => entry.Id).ToHashSet();
                entries = entries.Where(entry => diaryIds.Contains(entry.Id)).ToList();
            }

            ReplaceEntries(entries, selectedEntryId);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Re-runs whichever load produced the current list (all / by date /
    /// filtered), so refreshes after saves and deletes respect the mode the
    /// user is browsing in.
    /// </summary>
    public async Task RefreshAsync(
        Guid? selectedEntryId = null,
        IReadOnlyList<DiaryEntry>? diarySnapshot = null)
    {
        var keepId = selectedEntryId ?? SelectedEntry?.Id;
        if (_mode == ListMode.All && diarySnapshot is not null)
        {
            // Shared unlock-refresh snapshot: one metadata read feeds
            // every surface instead of each re-querying the library.
            IsBusy = true;
            try
            {
                ReplaceEntries(diarySnapshot, keepId);
            }
            finally
            {
                IsBusy = false;
            }

            return;
        }

        switch (_mode)
        {
            case ListMode.Date:
                await LoadByDateAsync(CurrentDate, keepId);
                break;
            case ListMode.Filter when _activeFilter is not null:
                await ApplyFilterAsync(_activeFilter, keepId);
                break;
            case ListMode.Directory when _directoryId is { } directoryId:
                await LoadDirectoryAsync(directoryId, keepId);
                break;
            default:
                await LoadAsync(keepId);
                break;
        }
    }

    private void ReplaceEntries(IReadOnlyList<DiaryEntry> entries, Guid? selectedEntryId)
    {
        Entries.Clear();
        foreach (var entry in entries)
        {
            Entries.Add(entry);
        }

        SelectedEntry = selectedEntryId is { } id
            ? Entries.FirstOrDefault(entry => entry.Id == id)
            : Entries.FirstOrDefault();
    }

    /// <summary>
    /// Refreshes one entry inside the current list (used after auto-save)
    /// without changing the selection or notifying the editor.
    /// </summary>
    public async Task UpdateEntryInPlaceAsync(Guid entryId)
    {
        var index = -1;
        for (var i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Id == entryId)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return;
        }

        var fresh = await _diaryRepository.GetByIdAsync(entryId);
        if (fresh is null)
        {
            return;
        }

        Entries[index] = fresh;
        if (SelectedEntry?.Id == entryId)
        {
            _suppressEntrySelected = true;
            SelectedEntry = fresh;
            _suppressEntrySelected = false;
        }
    }

    [RelayCommand]
    private async Task NewAsync()
    {
        await CreateNewEntryAsync();
    }

    /// <summary>
    /// Always creates a NEW entry for <see cref="CurrentDate"/> (one day can
    /// hold many entries; there is no get-or-create semantics anymore),
    /// selects it in the date's list and raises <see cref="EntryCreated"/>.
    /// Phase 3 B3 new-entry gate: while encryption is set up and the
    /// diary is locked, creation is refused (null is returned and
    /// <see cref="CreateRequiresUnlock"/> is set) — the shell opens the
    /// unlock page instead. An unlocked create lands encrypted directly
    /// via the repository save path, never through the bulk queue
    /// (plan §五.3).
    /// </summary>
    public async Task<DiaryEntry?> CreateNewEntryAsync(
        string? templateContent = null,
        Shiguang.Core.Entities.EntryEditorMode editorMode = Shiguang.Core.Entities.EntryEditorMode.Markdown,
        bool reloadList = true,
        Guid? directoryId = null)
    {
        CreateRequiresUnlock = false;
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            CreateRequiresUnlock = true;
            return null;
        }

        var now = DateTimeOffset.Now;
        var entry = new DiaryEntry
        {
            EditorMode = editorMode,
            // Stored sentinel, not the translated label. Mobile treats this
            // exact value as "no title", and the desktop list maps it when
            // drawing the card.
            Title = UiFormat.UntitledSentinel,
            // Body starts empty unless a template seeds it.
            // Markdown is the canonical format: new entries are
            // Markdown + wysiwyg, and template content is
            // normalized to Markdown on the way in (legacy HTML
            // templates convert; the template row is untouched).
            Content = templateContent is null
                ? string.Empty
                : Shiguang.Core.Entries.TemplateContent.ToMarkdown(templateContent),
            DiaryDate = CurrentDate,
            // Explicit directory wins; browsing a directory on desktop
            // creates into it; otherwise the life diary (the entity
            // default). The default-directory setting is a later step.
            DirectoryId = directoryId ?? CurrentDirectoryId
                ?? Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryId,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _diaryRepository.SaveAsync(entry);
        // Mobile direct-create passes reloadList:false — the
        // editor must open on the tap, not after a list reload
        // (decrypt + rebuild) the user cannot see yet; the shell
        // refreshes the stream underneath on EntryCreated.
        if (reloadList)
        {
            await LoadByDateAsync(CurrentDate, entry.Id);
        }
        EntryCreated?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedEntry is null)
        {
            return;
        }

        await _diaryRepository.DeleteAsync(SelectedEntry.Id);
        await LoadAsync();
        EntryDeleted?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedEntryChanged(DiaryEntry? value)
    {
        if (_suppressEntrySelected)
        {
            return;
        }

        EntrySelected?.Invoke(this, value);
    }

    protected override void OnLanguageChanged()
    {
        // Rebuild the visible rows so the title/timestamp converters run again.
        var selectedId = SelectedEntry?.Id;
        var snapshot = Entries.ToList();
        _suppressEntrySelected = true;
        Entries.Clear();
        foreach (var entry in snapshot)
        {
            Entries.Add(entry);
        }

        SelectedEntry = selectedId is { } id
            ? Entries.FirstOrDefault(entry => entry.Id == id)
            : Entries.FirstOrDefault();
        _suppressEntrySelected = false;
        base.OnLanguageChanged();
    }
}
