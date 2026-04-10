using CommunityToolkit.Mvvm.ComponentModel;
using Shiguang.Core.Entries;

namespace Shiguang.App.ViewModels;

public sealed partial class EditorStatusViewModel : ViewModelBase
{
    [ObservableProperty]
    private string _saveState = "Saved";

    [ObservableProperty]
    private int _wordCount;

    [ObservableProperty]
    private int _lineCount = 1;

    [ObservableProperty]
    private int _attachmentCount;

    [ObservableProperty]
    private int _tagCount;

    public void Update(EditorDocumentStatus status)
    {
        SaveState = status.SaveState;
        WordCount = status.WordCount;
        LineCount = status.LineCount;
    }
}
