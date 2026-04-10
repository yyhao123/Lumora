using Shiguang.Core.Entities;

namespace Shiguang.App.ViewModels;

public sealed class TagItemViewModel : ViewModelBase
{
    public TagItemViewModel(DiaryTag tag)
    {
        Id = tag.Id;
        Name = tag.Name;
        EntryCount = tag.EntryCount;
    }

    public Guid Id { get; }

    public string Name { get; }

    public int EntryCount { get; }

    public string DisplayText => $"{Name} ({EntryCount})";
}
