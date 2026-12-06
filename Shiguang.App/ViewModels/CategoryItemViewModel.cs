using CommunityToolkit.Mvvm.ComponentModel;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One row in the Categories panel. <see cref="CategoryId"/> null covers the
/// two pseudo rows: "All entries" (<see cref="IsAll"/>) and "Uncategorized".
/// </summary>
public sealed partial class CategoryItemViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _isSelected;

    public CategoryItemViewModel(Guid? categoryId, string name, int entryCount, bool isAll = false)
    {
        CategoryId = categoryId;
        Name = name;
        EntryCount = entryCount;
        IsAll = isAll;
    }

    public Guid? CategoryId { get; }

    public string Name { get; }

    public int EntryCount { get; }

    public bool IsAll { get; }

    public bool IsUncategorized => !IsAll && CategoryId is null;

    public bool IsRealCategory => CategoryId is not null;

    public string DisplayText => $"{Name} ({EntryCount})";

    public string Background => IsSelected ? "#F59E0B" : "Transparent";

    public string Foreground => IsSelected ? "#1F2325" : "#E6E8EA";

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(Background));
        OnPropertyChanged(nameof(Foreground));
    }
}
