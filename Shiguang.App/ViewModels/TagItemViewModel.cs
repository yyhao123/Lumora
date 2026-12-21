using CommunityToolkit.Mvvm.ComponentModel;
using Shiguang.Core.Entities;

namespace Shiguang.App.ViewModels;

public sealed partial class TagItemViewModel : ViewModelBase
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

    /// <summary>Desktop tag-cloud filter state, synced with the filter flyout chips.</summary>
    [ObservableProperty]
    private bool _isSelected;

    public string DisplayText => $"{Name} ({EntryCount})";
}
