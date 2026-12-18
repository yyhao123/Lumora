using FuX.Core.Aot.Localization;
using Shiguang.Core.Entries;
using Shiguang.Infrastructure.Data;

namespace Shiguang.App.ViewModels;

/// <summary>One row of the entry history panel.</summary>
public sealed class EntrySnapshotItemViewModel
{
    public EntrySnapshotItemViewModel(EntrySnapshot snapshot, IFuXLocalizer localizer)
    {
        Snapshot = snapshot;
        TimeText = localizer.GetFormatString("Format.DateTime", snapshot.CreatedAt.LocalDateTime);
        ReasonText = localizer.GetString(snapshot.Reason == EntrySnapshotReason.BeforeMarkdownConversion
            ? "Diary.History.Reason.Conversion"
            : "Diary.History.Reason.BeforeRestore");
        if (snapshot.DecryptionFailed)
        {
            PreviewText = localizer.GetString("Diary.History.DecryptionFailed");
        }
        else
        {
            var plain = TextStatistics.ToPlainText(snapshot.Content, snapshot.EditorMode);
            var compact = string.Join(" ", plain.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            PreviewText = compact.Length > 160 ? compact[..160] + "…" : compact;
            if (string.IsNullOrWhiteSpace(PreviewText))
            {
                PreviewText = localizer.GetString("Diary.History.EmptyBody");
            }
        }
    }

    public EntrySnapshot Snapshot { get; }

    public string TimeText { get; }

    public string ReasonText { get; }

    public string PreviewText { get; }

    public bool CanRestore => !Snapshot.DecryptionFailed;
}
