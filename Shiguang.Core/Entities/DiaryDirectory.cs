namespace Shiguang.Core.Entities;

/// <summary>
/// What a directory counts as. <see cref="Diary"/> directories feed the
/// diary timeline, streak, reminders and reports; <see cref="Knowledge"/>
/// directories are the personal knowledge base (technical notes etc.)
/// and stay out of every diary statistic. The kind is the statistics
/// switch, not an identity: several diary directories may exist and
/// their statistics merge.
/// </summary>
public enum DirectoryKind
{
    Diary = 0,
    Knowledge = 1,
}

/// <summary>
/// A user directory: the container an entry belongs to and the unit of
/// AI authorization (directory x client, see the AI access layer).
/// One entry belongs to exactly one directory, directories do not nest
/// (v1). The name is plaintext metadata, disclosed at the same level
/// as entry titles; the directory is an authorization boundary, not
/// an encryption boundary — body/attachment encryption is unchanged.
/// </summary>
public sealed class DiaryDirectory
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public DirectoryKind Kind { get; set; } = DirectoryKind.Knowledge;

    public int SortOrder { get; set; }

    /// <summary>Where new diary entries land when no directory is chosen.</summary>
    public bool IsDefault { get; set; }

    /// <summary>Optional purpose note shown in the directory editor (plaintext metadata).</summary>
    public string? Purpose { get; set; }

    /// <summary>Optional icon key / color key chosen in the editor (plaintext metadata).</summary>
    public string? Icon { get; set; }

    public string? Color { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Soft-delete marker; set = deleted (sync propagates the tombstone).</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>Number of live entries in this directory. Not stored; filled by list queries.</summary>
    public int EntryCount { get; set; }

    public bool IsLifeDiary => Id == DirectoryDefaults.LifeDiaryId;
}

/// <summary>
/// Well-known directory identities. The life-diary directory uses a
/// FIXED id on every device: two devices migrating concurrently each
/// create "the same" directory row, so sync converges on one logical
/// directory instead of two same-named ones splitting the entries.
/// Renaming it is fine (the id is the identity, not the name); it can
/// never be deleted.
/// </summary>
public static class DirectoryDefaults
{
    public static readonly Guid LifeDiaryId = Guid.Parse("d17ec70a-0000-4000-8000-000000000001");

    public const string LifeDiaryName = "生活日记";

    public static DiaryDirectory CreateLifeDiary(DateTimeOffset? createdAt = null) => new()
    {
        Id = LifeDiaryId,
        Name = LifeDiaryName,
        Kind = DirectoryKind.Diary,
        SortOrder = 0,
        IsDefault = true,
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
        UpdatedAt = createdAt ?? DateTimeOffset.UtcNow,
    };
}
