namespace Shiguang.Core.Sync;

/// <summary>
/// Boundary separating diary merge/business logic from the
/// concrete remote directory layout. Production uses
/// <see cref="CurrentDiaryRemoteLayout"/> (delegating verbatim to
/// <see cref="SyncLayout"/> — zero wire-format changes). Tests
/// supply alternate layouts to prove that moving the same logical
/// object to a different path never creates a new version or
/// alters merge adjudication.
/// </summary>
public interface IDiaryRemoteLayout
{
    string Root { get; }
    string LibraryMarkerPath { get; }
    string ManifestPath { get; }
    string ShardsDirectory { get; }
    string EntriesDirectory { get; }
    string TemplatesDirectory { get; }
    string AttachmentsDirectory { get; }
    string BootstrapDirectory { get; }

    string ShardPath(string deviceId);
    string EntryVersionPath(Guid entryId, string semanticHash);
    string TemplateVersionPath(Guid templateId, string semanticHash);
    string ObjectParentDirectory(string objectType);
    string ObjectDirectory(string objectType, Guid id);
    string ObjectVersionPath(string objectType, Guid id, string semanticHash);
    string AttachmentPath(string objectId);
    string BootstrapDeviceDirectory(string deviceId);
    string BootstrapHeadPath(string deviceId);
    string BootstrapPackPath(string deviceId, string packFile);
}

/// <summary>
/// Production layout backed directly by <see cref="SyncLayout"/>.
/// Guarantees 100% compatibility with existing server trees.
/// </summary>
public sealed class CurrentDiaryRemoteLayout : IDiaryRemoteLayout
{
    public static CurrentDiaryRemoteLayout Instance { get; } = new();

    private CurrentDiaryRemoteLayout()
    {
    }

    public string Root => SyncLayout.Root;
    public string LibraryMarkerPath => SyncLayout.LibraryMarkerPath;
    public string ManifestPath => SyncLayout.ManifestPath;
    public string ShardsDirectory => SyncLayout.ShardsDirectory;
    public string EntriesDirectory => SyncLayout.EntriesDirectory;
    public string TemplatesDirectory => SyncLayout.TemplatesDirectory;
    public string AttachmentsDirectory => SyncLayout.AttachmentsDirectory;
    public string BootstrapDirectory => SyncLayout.BootstrapDirectory;

    public string ShardPath(string deviceId) => SyncLayout.ShardPath(deviceId);

    public string EntryVersionPath(Guid entryId, string semanticHash) =>
        SyncLayout.EntryVersionPath(entryId, semanticHash);

    public string TemplateVersionPath(Guid templateId, string semanticHash) =>
        SyncLayout.TemplateVersionPath(templateId, semanticHash);

    public string ObjectParentDirectory(string objectType) =>
        objectType == SyncObjectType.Entry
            ? SyncLayout.EntriesDirectory
            : SyncLayout.TemplatesDirectory;

    public string ObjectDirectory(string objectType, Guid id) =>
        $"{ObjectParentDirectory(objectType)}/{id:D}";

    public string ObjectVersionPath(string objectType, Guid id, string semanticHash) =>
        objectType == SyncObjectType.Entry
            ? SyncLayout.EntryVersionPath(id, semanticHash)
            : SyncLayout.TemplateVersionPath(id, semanticHash);

    public string AttachmentPath(string objectId) =>
        SyncLayout.AttachmentPath(objectId);

    public string BootstrapDeviceDirectory(string deviceId) =>
        SyncLayout.BootstrapDeviceDirectory(deviceId);

    public string BootstrapHeadPath(string deviceId) =>
        SyncLayout.BootstrapHeadPath(deviceId);

    public string BootstrapPackPath(string deviceId, string packFile) =>
        SyncLayout.BootstrapPackPath(deviceId, packFile);
}
