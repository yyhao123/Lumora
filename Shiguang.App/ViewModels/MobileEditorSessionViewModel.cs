using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.App.Views;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The mobile editor session: opening entries, creating entries for
/// arbitrary dates （补记）, the meta chips + bottom sheets that replace
/// the desktop meta bar, and the insert bar above the keyboard. Split out
/// of MobileMainViewModel (architecture review item #1). Coordination
/// that spans features (list refreshes after close / create, shell status
/// text) is raised as events for the shell to handle.
/// </summary>
public sealed partial class MobileEditorSessionViewModel : LocalizedViewModelBase
{
    private readonly DiaryListViewModel _diaryList;
    private readonly IDiaryRepository _diaryRepository;
    private readonly IFilePickerService _filePickerService;
    private readonly MobileCardActionsViewModel _cardActions;

    [ObservableProperty]
    private bool _isEditorOpen;

    [ObservableProperty]
    private bool _isMetaSheetOpen;

    [ObservableProperty]
    private string _metaSheetTitle = string.Empty;

    private string _activeMetaSheet = string.Empty;

    public MobileEditorSessionViewModel(
        DiaryEditorViewModel diaryEditor,
        DiaryListViewModel diaryList,
        IDiaryRepository diaryRepository,
        IFilePickerService filePickerService,
        MobileCardActionsViewModel cardActions,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        DiaryEditor = diaryEditor;
        _diaryList = diaryList;
        _diaryRepository = diaryRepository;
        _filePickerService = filePickerService;
        _cardActions = cardActions;
        DiaryEditor.PropertyChanged += OnDiaryEditorPropertyChanged;
    }

    public DiaryEditorViewModel DiaryEditor { get; }

    /// <summary>Rows of the currently open editor meta bottom sheet (category / mood / weather).</summary>
    public ObservableCollection<MetaSheetOptionViewModel> MetaSheetOptions { get; } = [];

    /// <summary>Raised when the editor page closes via Back; the shell refreshes whichever tab is underneath.</summary>
    public event EventHandler? Closed;

    /// <summary>Raised after a new entry was created and opened; the shell refreshes the diary stream underneath.</summary>
    public event EventHandler? EntryCreated;

    /// <summary>Raised for status-line messages (insert failures, missing entries) the shell displays.</summary>
    public event Action<string>? StatusMessageRequested;

    // ---- Editor meta chips (mobile replacement for the desktop meta bar) ----

    public string CategoryChipText
    {
        get
        {
            var choice = DiaryEditor.SelectedCategoryChoice;
            var name = choice is { IsUncategorized: false }
                ? choice.Name
                : Localizer.GetString("Search.Uncategorized");
            return Localizer.GetFormatString("Mobile.Editor.CategoryChip", name);
        }
    }

    public string MoodChipText => Localizer.GetFormatString(
        "Mobile.Editor.MoodChip",
        DiaryEditor.SelectedMoodOption?.Value is null
            ? Localizer.GetString("Mobile.Editor.Unset")
            : DiaryEditor.SelectedMoodOption.Display);

    public string WeatherChipText => Localizer.GetFormatString(
        "Mobile.Editor.WeatherChip",
        DiaryEditor.SelectedWeatherOption?.Value is null
            ? Localizer.GetString("Mobile.Editor.Unset")
            : DiaryEditor.SelectedWeatherOption.Display);

    public string PinChipBackground => DiaryEditor.IsPinned ? "#D97706" : "#3A3F42";

    public string PinChipForeground => DiaryEditor.IsPinned ? "#FFF7ED" : "#E6E8EA";

    public string FavoriteChipBackground => DiaryEditor.IsFavorite ? "#D97706" : "#3A3F42";

    public string FavoriteChipForeground => DiaryEditor.IsFavorite ? "#FFF7ED" : "#E6E8EA";

    private void OnDiaryEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DiaryEditorViewModel.SelectedCategoryChoice):
                OnPropertyChanged(nameof(CategoryChipText));
                break;
            case nameof(DiaryEditorViewModel.SelectedMoodOption):
                OnPropertyChanged(nameof(MoodChipText));
                break;
            case nameof(DiaryEditorViewModel.SelectedWeatherOption):
                OnPropertyChanged(nameof(WeatherChipText));
                break;
            case nameof(DiaryEditorViewModel.IsPinned):
                OnPropertyChanged(nameof(PinChipBackground));
                OnPropertyChanged(nameof(PinChipForeground));
                break;
            case nameof(DiaryEditorViewModel.IsFavorite):
                OnPropertyChanged(nameof(FavoriteChipBackground));
                OnPropertyChanged(nameof(FavoriteChipForeground));
                break;
        }
    }

    // ---- Opening entries ----

    [RelayCommand]
    private async Task OpenCardAsync(MobileEntryCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        // A click that lands right after a long-press on the same card is
        // the finger lifting off the action-sheet gesture, not a tap.
        if (_cardActions.TryConsumeSuppression(card.EntryId))
        {
            return;
        }

        await OpenEntryAsync(card.EntryId);
    }

    [RelayCommand]
    private async Task OpenSearchResultAsync(SearchResultViewModel? result)
    {
        if (result is not null)
        {
            await OpenEntryAsync(result.EntryId);
        }
    }

    public async Task OpenEntryAsync(Guid entryId)
    {
        try
        {
            var entry = await _diaryRepository.GetByIdAsync(entryId);
            if (entry is null)
            {
                StatusMessageRequested?.Invoke("Entry not found");
                return;
            }

            DiaryEditor.LoadEntry(entry);
            IsEditorOpen = true;
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.OpenEntryAsync", ex);
            StatusMessageRequested?.Invoke($"Could not open the entry: {ex.Message}");
        }
    }

    [RelayCommand]
    private void Back()
    {
        IsEditorOpen = false;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    // ---- Creating entries ----

    /// <summary>FAB: new entry for today.</summary>
    [RelayCommand]
    private async Task NewEntryAsync()
    {
        await CreateEntryForDateAsync(DateOnly.FromDateTime(DateTime.Now));
    }

    /// <summary>Day-group header "+": another entry for that group's date （补记）.</summary>
    [RelayCommand]
    private async Task AddEntryForDateAsync(MobileTimelineDayViewModel? day)
    {
        if (day is not null)
        {
            await CreateEntryForDateAsync(day.Date);
        }
    }

    /// <summary>
    /// Creates a fresh entry for an arbitrary date and opens it in the
    /// editor. CreateNewEntryAsync always creates for the list's
    /// CurrentDate, so pin CurrentDate to the target date first — the same
    /// pattern the FAB path uses for today.
    /// </summary>
    public async Task CreateEntryForDateAsync(DateOnly date)
    {
        try
        {
            _diaryList.CurrentDate = date;
            var entry = await _diaryList.CreateNewEntryAsync();
            DiaryEditor.LoadEntry(entry);
            IsEditorOpen = true;
            EntryCreated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.CreateEntryForDateAsync", ex);
            StatusMessageRequested?.Invoke(Localizer.GetFormatString("Mobile.Editor.CreateFailed", ex.Message));
        }
    }

    // ---- Editor meta sheets ----

    [RelayCommand]
    private void OpenCategorySheet()
    {
        _activeMetaSheet = "category";
        MetaSheetTitle = Localizer.GetString("Mobile.Editor.ChooseCategory");
        MetaSheetOptions.Clear();
        foreach (var choice in DiaryEditor.CategoryChoices)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                choice.IsUncategorized ? Localizer.GetString("Search.Uncategorized") : choice.Name,
                Equals(choice, DiaryEditor.SelectedCategoryChoice),
                choice));
        }

        IsMetaSheetOpen = true;
    }

    [RelayCommand]
    private void OpenMoodSheet()
    {
        _activeMetaSheet = "mood";
        MetaSheetTitle = Localizer.GetString("Mobile.Editor.ChooseMood");
        MetaSheetOptions.Clear();
        foreach (var option in DiaryEditor.MoodOptions)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                option.Value is null ? Localizer.GetString("Mobile.Editor.Unset") : option.Display,
                Equals(option, DiaryEditor.SelectedMoodOption),
                option));
        }

        IsMetaSheetOpen = true;
    }

    [RelayCommand]
    private void OpenWeatherSheet()
    {
        _activeMetaSheet = "weather";
        MetaSheetTitle = Localizer.GetString("Mobile.Editor.ChooseWeather");
        MetaSheetOptions.Clear();
        foreach (var option in DiaryEditor.WeatherOptions)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                option.Value is null ? Localizer.GetString("Mobile.Editor.Unset") : option.Display,
                Equals(option, DiaryEditor.SelectedWeatherOption),
                option));
        }

        IsMetaSheetOpen = true;
    }

    /// <summary>
    /// Applies the tapped sheet row to the editor view-model. Setting the
    /// Selected*/Is* properties writes onto the open entry and marks it
    /// dirty, so persistence flows through the existing save / auto-save
    /// path exactly like the desktop meta bar.
    /// </summary>
    [RelayCommand]
    private void SelectMetaOption(MetaSheetOptionViewModel? option)
    {
        if (option is null)
        {
            return;
        }

        switch (_activeMetaSheet)
        {
            case "category":
                DiaryEditor.SelectedCategoryChoice = option.Value as CategoryChoice;
                break;
            case "mood":
                DiaryEditor.SelectedMoodOption = option.Value as EntryMetaOption;
                break;
            case "weather":
                DiaryEditor.SelectedWeatherOption = option.Value as EntryMetaOption;
                break;
        }

        IsMetaSheetOpen = false;
    }

    [RelayCommand]
    private void CloseMetaSheet()
    {
        IsMetaSheetOpen = false;
    }

    [RelayCommand]
    private void TogglePin()
    {
        DiaryEditor.IsPinned = !DiaryEditor.IsPinned;
    }

    [RelayCommand]
    private void ToggleFavorite()
    {
        DiaryEditor.IsFavorite = !DiaryEditor.IsFavorite;
    }

    // ---- Editor insert bar (mobile, sits above the keyboard) ----
    // Mirrors eDiary's Android editor: quick inserts while typing. Only the
    // actions the WebView editor natively supports are wired: image (same
    // picker + attachment pipeline as the desktop Insert Image command),
    // divider and code block (JS exec commands), and date / time (plain text
    // at the caret). Tables and generic file attachments have no editor
    // support, so they are deliberately not offered.

    [RelayCommand]
    private async Task InsertImageAsync()
    {
        if (!DiaryEditor.HasEntry)
        {
            return;
        }

        try
        {
            // Byte-based pick: on Android the system picker returns a
            // content:// URI, so the old path-based flow (PickFilesAsync +
            // File.ReadAllBytes) threw on a path that does not exist and the
            // failure only surfaced as a StatusMessage the editor page never
            // shows — a silent no-op. Reading through IStorageFile instead
            // works on every platform.
            var picked = await _filePickerService.PickFileContentAsync(
                new FilePickerRequest(Localizer.GetString("Dialog.InsertImage"), ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp"]));
            if (picked is null)
            {
                // Picker cancelled: stay silent.
                return;
            }

            var result = await DiaryEditor.InsertImageFromFileAsync(picked.Bytes, picked.FileName);
            if (result is null)
            {
                CrashLog.Step($"Mobile insert image: no result for '{picked.FileName}' ({picked.Bytes.Length} bytes)");
                StatusMessageRequested?.Invoke(Localizer.GetString("Shell.Status.InsertFailed"));
            }
            else
            {
                StatusMessageRequested?.Invoke(Localizer.GetString("Shell.Status.ImageInserted"));
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.InsertImageAsync", ex);
            StatusMessageRequested?.Invoke(Localizer.GetFormatString("Shell.Status.InsertFailedDetail", ex.Message));
        }
    }

    [RelayCommand]
    private void InsertDivider()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.Divider);
    }

    [RelayCommand]
    private void InsertCodeBlock()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.Code);
    }

    [RelayCommand]
    private void InsertDate()
    {
        DiaryEditor.RequestTextInsert(Localizer.GetFormatString("Format.Date", DateTime.Now));
    }

    [RelayCommand]
    private void InsertTime()
    {
        DiaryEditor.RequestTextInsert(DateTime.Now.ToString("HH:mm"));
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(CategoryChipText));
        OnPropertyChanged(nameof(MoodChipText));
        OnPropertyChanged(nameof(WeatherChipText));
        if (IsMetaSheetOpen)
        {
            switch (_activeMetaSheet)
            {
                case "category":
                    OpenCategorySheet();
                    break;
                case "mood":
                    OpenMoodSheet();
                    break;
                case "weather":
                    OpenWeatherSheet();
                    break;
            }
        }

        base.OnLanguageChanged();
    }
}
