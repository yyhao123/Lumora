namespace Shiguang.Core.Platform;

public sealed record FilePickerRequest(string Title, IReadOnlyList<string> FileTypes);
