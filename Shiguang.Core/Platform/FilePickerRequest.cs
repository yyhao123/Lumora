namespace Shiguang.Core.Platform;

/// <summary>
/// One file-picker invocation. <see cref="FileTypeLabel"/> is the
/// human-readable name of the file-type filter shown by the native
/// dialog (Avalonia's FilePickerFileType name — on desktop it is
/// literally rendered in the dialog's filter dropdown). It defaults
/// to "Images" because the diary image insert was the picker's first
/// and, for a long time, only consumer; every other consumer MUST
/// pass its own label (B4 review M2: the SSH private-key import
/// briefly shipped wearing the "Images" label simply because the
/// shared service had it hardcoded — the label belongs to the
/// request, not to the service).
/// </summary>
public sealed record FilePickerRequest(
    string Title,
    IReadOnlyList<string> FileTypes,
    string FileTypeLabel = "Images");
