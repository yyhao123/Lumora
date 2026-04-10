using System.Collections.ObjectModel;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

public sealed class TagPanelViewModel : ViewModelBase
{
    private readonly IDiaryTagRepository _tagRepository;

    public TagPanelViewModel(IDiaryTagRepository tagRepository)
    {
        _tagRepository = tagRepository;
    }

    public ObservableCollection<TagItemViewModel> Tags { get; } = [];

    public async Task LoadAsync()
    {
        var tags = await _tagRepository.ListAsync();
        Tags.Clear();
        Tags.Add(new TagItemViewModel(new DiaryTag { Name = "All entries", EntryCount = tags.Sum(tag => tag.EntryCount) }));
        foreach (var tag in tags)
        {
            Tags.Add(new TagItemViewModel(tag));
        }
    }
}
