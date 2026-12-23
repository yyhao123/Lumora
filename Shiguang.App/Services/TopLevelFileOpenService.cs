using Avalonia.Controls;
using Shiguang.Core.Platform;

namespace Shiguang.App.Services;

/// <summary>
/// Shared <see cref="IFileOpenService"/> backed by the shell
/// TopLevel's launcher (the same registration pattern as
/// <see cref="TopLevelExternalLinkService"/>): the launcher resolves
/// the file's system handler on desktop heads. Android registers its
/// FileProvider implementation through
/// <see cref="PlatformServiceOverrides"/> instead, because the
/// launcher cannot mint a <c>content://</c> URI for internal files.
/// </summary>
public sealed class TopLevelFileOpenService : IFileOpenService
{
    public static TopLevel? TopLevel { get; set; }

    public async Task<bool> OpenFileAsync(string localPath, string? contentType = null, CancellationToken cancellationToken = default)
    {
        var topLevel = TopLevel;
        if (topLevel is null || !File.Exists(localPath))
        {
            return false;
        }

        try
        {
            var file = await topLevel.StorageProvider.TryGetFileFromPathAsync(new Uri(localPath));
            if (file is null)
            {
                return false;
            }

            return await topLevel.Launcher.LaunchFileAsync(file);
        }
        catch
        {
            // No handler / platform refusal surfaces as "not opened",
            // never as a crash on a card tap.
            return false;
        }
    }

    /// <summary>
    /// Desktop has no content-provider equivalent: the system
    /// handler can only be handed a real file path, and writing a
    /// plaintext temp file is exactly what attachment encryption
    /// forbids. Honest false — the attachment still views in-app
    /// (images) and can be exported, with the export labelled
    /// plaintext. Android serves it from memory instead.
    /// </summary>
    public Task<bool> OpenEncryptedAttachmentAsync(
        EncryptedAttachmentOpenRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
