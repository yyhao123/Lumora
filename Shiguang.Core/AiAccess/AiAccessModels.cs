namespace Shiguang.Core.AiAccess;

/// <summary>
/// One top-level directory x client authorization level (grants are
/// stored on the root only; subdirectories inherit the root grant).
/// Default is
/// <see cref="Off"/> for every pair; a directory with no permission
/// row is off. WriteOnly is the drop-box tier: the client can create
/// (and append to its own creations) but can never read back, search,
/// or even see entry counts.
/// </summary>
public enum AiPermissionLevel
{
    Off = 0,
    Read = 1,
    ReadWrite = 2,
    WriteOnly = 3,
}

public static class AiPermissionLevelExtensions
{
    public static bool CanRead(this AiPermissionLevel level) =>
        level is AiPermissionLevel.Read or AiPermissionLevel.ReadWrite;

    public static bool CanWrite(this AiPermissionLevel level) =>
        level is AiPermissionLevel.ReadWrite or AiPermissionLevel.WriteOnly;

    public static string ToWire(this AiPermissionLevel level) => level switch
    {
        AiPermissionLevel.Read => "read",
        AiPermissionLevel.ReadWrite => "read_write",
        AiPermissionLevel.WriteOnly => "write_only",
        _ => "off",
    };

    public static AiPermissionLevel FromWire(string? wire) => wire switch
    {
        "read" => AiPermissionLevel.Read,
        "read_write" => AiPermissionLevel.ReadWrite,
        "write_only" => AiPermissionLevel.WriteOnly,
        _ => AiPermissionLevel.Off,
    };
}

/// <summary>
/// One external AI client paired with this device (e.g. Codex on the
/// desktop). Local-only: never synced. Only the token HASH is stored;
/// the plaintext token exists once at pairing time and afterwards
/// only inside the bridge config file the app writes (0600).
/// </summary>
public sealed class AiClientRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Model provider behind the client, for the disclosure text (e.g. "OpenAI"). Null = generic wording.</summary>
    public string? ProviderName { get; set; }

    public string TokenHash { get; set; } = string.Empty;

    /// <summary>First characters of the token, for UI recognition only.</summary>
    public string TokenPrefix { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public bool IsUsable(DateTimeOffset now) =>
        RevokedAt is null && (ExpiresAt is null || ExpiresAt > now);
}

/// <summary>One directory x client grant. Absence of a row means Off.</summary>
public sealed class AiDirectoryPermission
{
    public Guid DirectoryId { get; set; }

    public Guid ClientId { get; set; }

    public AiPermissionLevel Level { get; set; } = AiPermissionLevel.Off;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One AI-access audit row (local-only, never synced). Detail is a
/// small JSON summary (title, sizes, query) — never body text, so
/// the audit log cannot become a second plaintext diary.
/// </summary>
public sealed class AiAuditRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClientId { get; set; }

    public string Tool { get; set; } = string.Empty;

    public Guid? DirectoryId { get; set; }

    public Guid? EntryId { get; set; }

    /// <summary>read / search / create / append / update / delete / denied</summary>
    public string Action { get; set; } = string.Empty;

    public string? Detail { get; set; }

    /// <summary>"ok" or an error code.</summary>
    public string Result { get; set; } = "ok";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Batch-3 audit summary counts (read / write / denied).</summary>
public sealed record AiAuditSummary(int Reads, int Writes, int Denied);

/// <summary>Error codes returned to AI clients. NOT_FOUND deliberately merges "missing" and "no permission".</summary>
public static class AiErrorCodes
{
    public const string Unauthorized = "UNAUTHORIZED";
    public const string Locked = "LOCKED";
    public const string NotFound = "NOT_FOUND";
    public const string PermissionDenied = "PERMISSION_DENIED";
    public const string RateLimited = "RATE_LIMITED";
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";
    public const string ValidationError = "VALIDATION_ERROR";
    public const string Disabled = "AI_ACCESS_DISABLED";
    public const string VersionConflict = "VERSION_CONFLICT";
}

/// <summary>Uniform action result: either data, or a code + a human sentence the model can relay.</summary>
public sealed record AiActionResult<T>(bool Ok, T? Data, string? ErrorCode, string? Message)
{
    public static AiActionResult<T> Success(T data) => new(true, data, null, null);

    public static AiActionResult<T> Fail(string code, string message) => new(false, default, code, message);
}

/// <summary>
/// One directory as an AI client sees it in list_directories: every
/// authorized root (permission != off) plus its whole subtree.
/// Permission is the inherited root grant, Kind the root kind,
/// EntryCount includes subdirectories (null for write-only: even
/// the count is information), ParentId/Path/Depth place the node in
/// the tree (top level: ParentId null, Depth 1, Path = name).
/// Unauthorized trees are absent entirely — name and count included.
/// </summary>
public sealed record AiDirectoryInfo(
    Guid Id, string Name, string Kind, string Permission, int? EntryCount,
    Guid? ParentId = null, string Path = "", int Depth = 1);

public sealed record AiSearchHit(
    Guid EntryId, Guid DirectoryId, string DirectoryName, string Title,
    string Date, string Snippet, string Version);

public sealed record AiSearchResult(IReadOnlyList<AiSearchHit> Hits, int Total);

public sealed record AiEntryContent(
    Guid EntryId, Guid DirectoryId, string DirectoryName, string Title,
    string Date, IReadOnlyList<string> Tags, string ContentMarkdown,
    string Version, string UpdatedAt, string Source, bool Truncated);

public sealed record AiCreateResult(Guid EntryId, string Version, bool AlreadyExisted);

public sealed record AiAppendResult(Guid EntryId, string Version);

public sealed record AiUpdateResult(Guid EntryId, string Version, int OldChars, int NewChars);

/// <summary>Delete = recycle bin (restorable by the user), never permanent.</summary>
public sealed record AiDeleteResult(Guid EntryId, string Title);
