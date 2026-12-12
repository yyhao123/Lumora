using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entries;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The mobile 收藏 tab: the favorites card stream. Split out of
/// MobileMainViewModel (architecture review item #1); refreshes run
/// through the same DiaryListFilter pipeline as the desktop panels.
/// </summary>
public sealed partial class MobileFavoritesViewModel : LocalizedViewModelBase
{
    private readonly DiaryListViewModel _diaryList;

    public MobileFavoritesViewModel(DiaryListViewModel diaryList, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryList = diaryList;
    }

    /// <summary>Favorites tab stream: favorite entry cards, newest activity first.</summary>
    public ObservableCollection<MobileEntryCardViewModel> FavoriteCards { get; } = [];

    public bool HasNoFavorites => FavoriteCards.Count == 0;

    /// <summary>Lock cleanup (C2 R4): favorite cards leave memory.</summary>
    public void ClearForLock()
    {
        FavoriteCards.Clear();
        OnPropertyChanged(nameof(HasNoFavorites));
    }

    public async Task RefreshFavoritesAsync()
    {
        await _diaryList.ApplyFilterAsync(new DiaryListFilter(FavoritesOnly: true));
        FavoriteCards.Clear();
        foreach (var entry in _diaryList.Entries)
        {
            FavoriteCards.Add(new MobileEntryCardViewModel(entry));
        }

        OnPropertyChanged(nameof(HasNoFavorites));
    }

    protected override void OnLanguageChanged()
    {
        _ = RefreshFavoritesAsync();
        base.OnLanguageChanged();
    }
}
