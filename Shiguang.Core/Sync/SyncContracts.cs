namespace Shiguang.Core.Sync;

/// <summary>
/// Shared diary-sync contracts spoken by the V4 content engine
/// adapter (<c>V4DiarySyncService</c>), the sync coordinator and
/// the settings/wizard UI. Extracted from the legacy engine
/// files when V4 became the only diary sync engine
/// (2026-12-25, after real-device dual-end verification).
/// </summary>
public sealed record SyncResult(
    SyncOutcome Outcome,
    int Pushed = 0,
    int Pulled = 0,
    int TombstonesApplied = 0,
    int GcDeleted = 0,
    int PendingCount = 0,
    DateTimeOffset? NextEligibleAt = null,
    string? Detail = null,
    SyncRoundMetrics? Metrics = null);

/// <summary>Capability bits the B3 wizard/settings must surface (B1 review deviation 4).</summary>
public sealed record SyncCapabilityInfo(
    bool? IfMatchEnforced, bool? IfNoneMatchEnforced,
    bool? StrongETags, bool? PropFindWorks);

/// <summary>Status-page data surface (B3 renders; B2 prepares).</summary>
public sealed record SyncStatus(
    int PendingCount,
    DateTimeOffset? LastSyncAt,
    DateTimeOffset? BackoffUntil,
    bool WaitingForBudget,
    int RequestsInWindow,
    long UploadedBytesThisMonth,
    IReadOnlyList<SyncMissingAttachment> MissingAttachments,
    SyncCapabilityInfo Capabilities,
    bool PasswordChangedElsewhere,
    bool KeyMaterialConflict,
    string? DeviceId,
    string? LibraryId,
    string? Mode,
    TimeSpan? ClockSkew = null,
    int RequestBudget = WebDavRequestGate.FreeTierBudget,
    DateTimeOffset? BudgetRecoveryAt = null);

/// <summary>The join four-way decision (freeze 3), plus the honest stops around it.</summary>
public enum SyncJoinCase
{
    /// <summary>服务端为空、本地有库 → 初始化上传。</summary>
    Initialize,

    /// <summary>服务端有库、本地空本 → 输该库口令加入（空本模板/分类/设置保留上行）。</summary>
    EmptyBookJoin,

    /// <summary>同钥 → 正常合并（DeviceId 冲突时换新 id）。</summary>
    SameKeyMerge,

    /// <summary>异钥且本地有数据 → 拒绝合并，三选一。</summary>
    DifferentKeyRefused,

    Locked,

    /// <summary>本机还没有日记本（未设口令、无密钥材料）→ 先建本再加入，不是「已上锁」。</summary>
    NoLocalBook,
    EncryptionGateBlocked,

    /// <summary>服务端库 schema 高于本端支持版本 → 先升级应用，不加入。</summary>
    UpgradeRequired,

    /// <summary>
    /// 服务端目录非空但不是本格式的库（旧格式/其他数据/损坏标记）→
    /// 明确拒绝且不提供清空选项，原数据永不被本端修改。
    /// </summary>
    ForeignLibraryRefused,
}

/// <summary>Everything the join wizard renders for one assessment.</summary>
public sealed record SyncJoinAssessment(
    SyncJoinCase Case,
    SyncLocalInventory Inventory,
    string? Mode,
    int? RemoteEntryCount,
    bool DeviceIdConflict,
    string? Detail = null);
