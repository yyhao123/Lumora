using System.Collections.ObjectModel;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed class ArchivePanelViewModel : ViewModelBase
{
    private readonly IDiaryArchiveService _archiveService;

    public ArchivePanelViewModel(IDiaryArchiveService archiveService)
    {
        _archiveService = archiveService;
    }

    public ObservableCollection<ArchiveNodeViewModel> Nodes { get; } = [];

    public async Task LoadAsync()
    {
        var nodes = await _archiveService.GetArchiveAsync();
        Nodes.Clear();
        foreach (var node in nodes)
        {
            Nodes.Add(new ArchiveNodeViewModel(node));
        }
    }
}
