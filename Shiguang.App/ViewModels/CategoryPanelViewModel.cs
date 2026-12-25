using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Categories panel: lists categories with live entry counts, filters the
/// diary list on selection, and manages categories inline (add / rename /
/// delete via the edit row). Deleting a category keeps its entries — they
/// become uncategorized (repository behavior).
/// </summary>
public sealed partial class CategoryPanelViewModel : LocalizedViewModelBase
{
    private readonly IDiaryCategoryRepository _categoryRepository;
    private readonly IDiaryRepository _diaryRepository;

    // Signature of the last filter raised via FilterChanged ("all" by
    // default). Reloading the panel (e.g. after an entry was saved) keeps
    // the same selection and must not re-raise: the shell refreshes the
    // list itself in a mode-aware way, and a spurious event would yank the
    // list out of date browsing into the category filter.
    private string _lastFilterSignature = "all";

    [ObservableProperty]
    private CategoryItemViewModel? _selectedItem;

    [ObservableProperty]
    private string _editName = string.Empty;

    public CategoryPanelViewModel(
        IDiaryCategoryRepository categoryRepository,
        IDiaryRepository diaryRepository,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _categoryRepository = categoryRepository;
        _diaryRepository = diaryRepository;
    }

    public ObservableCollection<CategoryItemViewModel> Items { get; } = [];

    /// <summary>Lock cleanup (C2 R4): category names/counts leave memory.</summary>
    public void ClearForLock() => Items.Clear();

    /// <summary>The list filter implied by the current selection; null means "no filter, show everything".</summary>
    public event EventHandler<DiaryListFilter?>? FilterChanged;

    /// <summary>Categories were created/renamed/deleted; pickers elsewhere should reload their choices.</summary>
    public event EventHandler? CategoriesChanged;

    public async Task LoadAsync(
        Guid? keepCategoryId = null,
        IReadOnlyList<DiaryEntry>? allEntriesSnapshot = null)
    {
        var categories = await _categoryRepository.ListAsync();
        // Counts only — metadata, never bodies. The snapshot is the
        // ALL-directories list (AllEntries/uncategorized counts span
        // knowledge directories too, unlike the diary-kind snapshot).
        var entries = allEntriesSnapshot ?? await _diaryRepository.ListMetadataAsync();
        var selectedId = keepCategoryId ?? SelectedItem?.CategoryId;
        var wasAll = SelectedItem?.IsAll ?? true;
        var wasUncategorized = SelectedItem?.IsUncategorized ?? false;

        Items.Clear();
        Items.Add(new CategoryItemViewModel(null, Localizer.GetString("Panel.AllEntries"), entries.Count, isAll: true));
        Items.Add(new CategoryItemViewModel(null, Localizer.GetString("Search.Uncategorized"), entries.Count(entry => entry.CategoryId is null)));
        foreach (var category in categories)
        {
            Items.Add(new CategoryItemViewModel(category.Id, category.Name, category.EntryCount));
        }

        SelectedItem = wasAll
            ? Items[0]
            : wasUncategorized
                ? Items[1]
                : Items.FirstOrDefault(item => item.CategoryId == selectedId) ?? Items[0];
    }

    partial void OnSelectedItemChanged(CategoryItemViewModel? value)
    {
        foreach (var item in Items)
        {
            item.IsSelected = item == value;
        }

        EditName = value is { IsRealCategory: true } ? value.Name : string.Empty;

        var signature = value is null || value.IsAll
            ? "all"
            : value.IsUncategorized
                ? "uncategorized"
                : $"category:{value.CategoryId}";
        if (signature == _lastFilterSignature)
        {
            return;
        }

        _lastFilterSignature = signature;
        if (value is null || value.IsAll)
        {
            FilterChanged?.Invoke(this, null);
        }
        else if (value.IsUncategorized)
        {
            FilterChanged?.Invoke(this, new DiaryListFilter(UncategorizedOnly: true));
        }
        else
        {
            FilterChanged?.Invoke(this, new DiaryListFilter(CategoryId: value.CategoryId));
        }
    }

    [RelayCommand]
    private void Select(CategoryItemViewModel? item)
    {
        if (item is not null)
        {
            SelectedItem = item;
        }
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        var name = EditName.Trim();
        if (name.Length == 0)
        {
            return;
        }

        var created = await _categoryRepository.CreateAsync(name);
        EditName = string.Empty;
        await LoadAsync(created.Id);
        CategoriesChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (SelectedItem is not { IsRealCategory: true } item || item.CategoryId is not { } id)
        {
            return;
        }

        var name = EditName.Trim();
        if (name.Length == 0 || name == item.Name)
        {
            return;
        }

        await _categoryRepository.RenameAsync(id, name);
        await LoadAsync(id);
        CategoriesChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedItem is not { IsRealCategory: true } item || item.CategoryId is not { } id)
        {
            return;
        }

        await _categoryRepository.DeleteAsync(id);
        SelectedItem = Items.Count > 0 ? Items[0] : null;
        await LoadAsync();
        CategoriesChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnLanguageChanged()
    {
        _ = LoadAsync();
        base.OnLanguageChanged();
    }
}
