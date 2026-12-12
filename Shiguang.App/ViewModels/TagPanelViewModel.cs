using System.Collections.ObjectModel;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

public sealed class TagPanelViewModel : LocalizedViewModelBase
{
    private readonly IDiaryTagRepository _tagRepository;

    public TagPanelViewModel(IDiaryTagRepository tagRepository, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _tagRepository = tagRepository;
    }

    public ObservableCollection<TagItemViewModel> Tags { get; } = [];

    /// <summary>Real tags only (no "all entries" pseudo row) — the desktop tag cloud (redesign) renders these as capsules.</summary>
    public ObservableCollection<TagItemViewModel> CloudTags { get; } = [];

    /// <summary>Lock cleanup (C2 R4): tag names/counts leave memory.</summary>
    public void ClearForLock()
    {
        Tags.Clear();
        CloudTags.Clear();
    }

    public async Task LoadAsync()
    {
        var tags = await _tagRepository.ListAsync();
        Tags.Clear();
        CloudTags.Clear();
        Tags.Add(new TagItemViewModel(new DiaryTag
        {
            Name = Localizer.GetString("Panel.AllEntries"),
            EntryCount = tags.Sum(tag => tag.EntryCount),
        }));
        foreach (var tag in tags)
        {
            Tags.Add(new TagItemViewModel(tag));
            CloudTags.Add(new TagItemViewModel(tag));
        }
    }

    protected override void OnLanguageChanged()
    {
        _ = LoadAsync();
        base.OnLanguageChanged();
    }
}
