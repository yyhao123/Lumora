using System.IO.Compression;
using System.Text.RegularExpressions;
using Shiguang.Core.Attachments;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.Services;

public sealed partial class AttachmentExportFileService(
    IExportFileService destination,
    IAttachmentRepository attachments,
    IAttachmentStorageService storage) : IExportFileService
{
    public Task<string?> SaveBinaryFileAsync(string fileName, byte[] bytes, string mimeType,
        CancellationToken cancellationToken = default) =>
        destination.SaveBinaryFileAsync(fileName, bytes, mimeType, cancellationToken);

    public async Task<string?> SaveTextFileAsync(string fileName, string content,
        CancellationToken cancellationToken = default)
    {
        if (!Path.GetExtension(fileName).Equals(".md", StringComparison.OrdinalIgnoreCase)
            || !content.Contains("attachments/", StringComparison.OrdinalIgnoreCase))
        {
            return await destination.SaveTextFileAsync(fileName, content, cancellationToken).ConfigureAwait(false);
        }

        var rowsByEntry = new Dictionary<Guid, IReadOnlyList<DiaryAttachment>>();
        var files = new Dictionary<string, DiaryAttachment>(StringComparer.Ordinal);
        foreach (Match match in ReferencePattern().Matches(content))
        {
            var entryFolder = match.Groups["entry"].Value;
            var name = Uri.UnescapeDataString(match.Groups["name"].Value);
            if (!Guid.TryParse(entryFolder, out var entryId) || name is "" or "." or ".."
                || name.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            {
                continue;
            }

            if (!rowsByEntry.TryGetValue(entryId, out var rows))
            {
                rows = await attachments.ListByEntryAsync(entryId, cancellationToken).ConfigureAwait(false);
                rowsByEntry.Add(entryId, rows);
            }

            var row = rows.FirstOrDefault(item => string.Equals(name, StoredName(item), StringComparison.OrdinalIgnoreCase));
            if (row is null && Path.GetFileNameWithoutExtension(name).LastIndexOf('_') is var separator && separator > 0)
            {
                var prefix = name[..(separator + 1)];
                var extension = Path.GetExtension(name);
                var candidates = rows.Where(item => StoredName(item).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && StoredName(item).EndsWith(extension, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                row = candidates.Length == 1 ? candidates[0] : null;
            }

            if (row is not null)
            {
                files.TryAdd($"attachments/{entryFolder}/{name}", row);
            }
        }

        if (files.Count == 0)
        {
            return await destination.SaveTextFileAsync(fileName, content, cancellationToken).ConfigureAwait(false);
        }

        using var archiveBytes = new MemoryStream();
        using (var archive = new ZipArchive(archiveBytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var markdown = new StreamWriter(archive.CreateEntry(Path.GetFileName(fileName)).Open()))
            {
                await markdown.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
            }

            foreach (var (name, attachment) in files)
            {
                await using var source = await storage.OpenReadAsync(attachment, cancellationToken).ConfigureAwait(false);
                await using var entry = archive.CreateEntry(name).Open();
                await source.CopyToAsync(entry, cancellationToken).ConfigureAwait(false);
            }
        }

        return await destination.SaveBinaryFileAsync(Path.ChangeExtension(fileName, ".zip"),
            archiveBytes.ToArray(), "application/zip", cancellationToken).ConfigureAwait(false);
    }

    private static string StoredName(DiaryAttachment attachment) =>
        AttachmentCrypto.LogicalName(Path.GetFileName(attachment.LocalPath));

    [GeneratedRegex("""attachments/(?<entry>[a-f0-9-]{32,36})/(?<name>[^\s"'<>)]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ReferencePattern();
}
