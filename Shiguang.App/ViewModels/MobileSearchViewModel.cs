using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The mobile 搜索 tab: keyword search with highlighted result cards.
/// Split out of MobileMainViewModel (architecture review item #1).
/// Opening a result is the editor session's job; the shell routes the
/// tapped card there.
/// </summary>
public sealed partial class MobileSearchViewModel : ViewModelBase
{
    private readonly IDiarySearchService _searchService;

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _hasSearched;

    [ObservableProperty]
    private string _searchStatusText = string.Empty;

    public MobileSearchViewModel(IDiarySearchService searchService)
    {
        _searchService = searchService;
    }

    public ObservableCollection<SearchResultViewModel> SearchResults { get; } = [];

    public bool HasSearchStatus => SearchStatusText.Length > 0;

    partial void OnSearchStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchStatus));
    }

    /// <summary>Runs the search for the current keyword (also called by the shell when returning from the editor).</summary>
    [RelayCommand]
    public async Task SearchAsync()
    {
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
            SearchResults.Add(new SearchResultViewModel(result, keyword));
        }

        HasSearched = true;
        SearchStatusText = results.Count == 0 ? "没有找到匹配的日记" : $"共 {results.Count} 条结果";
    }
}
