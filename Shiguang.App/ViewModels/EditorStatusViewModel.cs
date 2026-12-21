using CommunityToolkit.Mvvm.ComponentModel;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entries;

namespace Shiguang.App.ViewModels;

public sealed partial class EditorStatusViewModel : LocalizedViewModelBase
{
    [ObservableProperty]
    private string _saveState = string.Empty;

    public EditorStatusViewModel(IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        SaveState = Localizer.GetString("Diary.Editor.Saved");
    }

    public string WordCountText => Localizer.GetFormatString("Format.Words", WordCount);

    public string MobileWordCountText => Localizer.GetFormatString("Mobile.Editor.WordCount", WordCount);

    public string LineCountText => Localizer.GetFormatString("Format.Lines", LineCount);

    public string AttachmentCountText => Localizer.GetFormatString("Format.Attachments", AttachmentCount);

    public string TagCountText => Localizer.GetFormatString("Format.Tags", TagCount);

    partial void OnWordCountChanged(int value)
    {
        OnPropertyChanged(nameof(WordCountText));
        OnPropertyChanged(nameof(MobileWordCountText));
    }

    partial void OnLineCountChanged(int value) => OnPropertyChanged(nameof(LineCountText));

    partial void OnAttachmentCountChanged(int value) => OnPropertyChanged(nameof(AttachmentCountText));

    partial void OnTagCountChanged(int value) => OnPropertyChanged(nameof(TagCountText));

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
        AttachmentCount = status.AttachmentCount;
        TagCount = status.TagCount;
    }
}
