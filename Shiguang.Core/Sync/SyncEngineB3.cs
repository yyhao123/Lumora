using System.Globalization;
using System.Text.Json;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;

namespace Shiguang.Core.Sync;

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
}

/// <summary>Everything the join wizard renders for one assessment.</summary>
public sealed record SyncJoinAssessment(
    SyncJoinCase Case,
    SyncLocalInventory Inventory,
    string? Mode,
    int? RemoteEntryCount,
    bool DeviceIdConflict,
    string? Detail = null);

/// <summary>
/// B3 engine surface: join four-way flow, server wipe,
/// password alignment and clock-skew measurement.
/// (Conflict adjudication was removed by the publish-order
/// policy: last-sync wins, losers are overwritten.) The wizard/settings UI (B3) drives these; the
/// merge core and round logic stay in SyncEngine.cs.
/// </summary>
public sealed partial class SyncEngine
{
    /// <summary>
    /// Reads the library marker (+ manifest for counts/device
    /// check) and classifies the join case. The manifest is
    /// read WITHOUT HMAC trust here: with a different key it
    /// cannot verify, and everything taken from it at this
    /// stage is display material or the key material whose
    /// integrity is proven by the fingerprint check at unwrap
    /// time. Nothing is written.
    /// </summary>
    public Task<SyncJoinAssessment> AssessJoinAsync(
        CancellationToken cancellationToken = default) =>
        AssessJoinCoreAsync(null, cancellationToken);

    // Stack-scoped to a single confirmation. Never retain a pre-password
    // view for a later device check, key adoption or formal sync round.
    private sealed class JoinRead
    {
        public SyncLibraryMarker? Marker;
        public SyncKeyMaterial? Material;
    }

    private async Task<SyncJoinAssessment> AssessJoinCoreAsync(
        JoinRead? read, CancellationToken cancellationToken)
    {
        var inventory = await _store.GetLocalInventoryAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!_session.HasEncryption)
        {
            // First run without a book (desktop join,
            // 2026-12-15): the server library already carries
            // password-wrapped key material, so joining is
            // just entering the diary password — no local book
            // creation first. Only an empty server needs a
            // local book before it can be initialized.
            var existing = await _transport.ReadLibraryMarkerAsync(cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null && !SyncManifest.SupportsSchema(existing.SchemaVersion))
                return new SyncJoinAssessment(SyncJoinCase.UpgradeRequired, inventory, existing.Mode, null, false);
            if (read is not null) read.Marker = existing;
            if (existing is null)
            {
                return new SyncJoinAssessment(
                    SyncJoinCase.NoLocalBook, inventory, null, 0, false);
            }

            return new SyncJoinAssessment(
                inventory.IsEmptyBook
                    ? SyncJoinCase.EmptyBookJoin
                    : SyncJoinCase.DifferentKeyRefused,
                inventory, existing.Mode, null, false);
        }

        if (!_session.IsUnlocked)
        {
            return new SyncJoinAssessment(
                SyncJoinCase.Locked, inventory, null, null, false);
        }

        var gate = await CheckEncryptionGateAsync(cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return new SyncJoinAssessment(
                SyncJoinCase.EncryptionGateBlocked, inventory, null, null, false,
                gate.Detail);
        }

        var marker = await _transport.ReadLibraryMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (marker is null)
        {
            return new SyncJoinAssessment(
                SyncJoinCase.Initialize, inventory, null, 0, false);
        }

        if (!SyncManifest.SupportsSchema(marker.SchemaVersion))
        {
            return new SyncJoinAssessment(
                SyncJoinCase.UpgradeRequired, inventory, marker.Mode, null, false,
                "同步库 schema 高于本端支持版本，请升级应用。");
        }

        var deviceIdForRead = await _store.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
        var (manifest, _, shardDeviceIds) = await ReadRemoteViewAsync(
            marker, deviceIdForRead, cancellationToken).ConfigureAwait(false);
        if (manifest is not null && !SyncManifest.SupportsSchema(manifest.SchemaVersion))
            return new SyncJoinAssessment(SyncJoinCase.UpgradeRequired, inventory, marker.Mode, null, false);
        if (read is not null)
        {
            read.Marker = marker;
            read.Material = manifest?.KeyMaterial;
        }
        var remoteEntries = manifest?.Descriptors
            .Count(d => d.ObjectType == SyncObjectType.Entry);
        var sameKey = string.Equals(
            marker.KeyFingerprint, _session.SyncKeyFingerprint, StringComparison.Ordinal);
        if (sameKey)
        {
            var deviceId = await _store.EnsureDeviceIdAsync(
                _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
            var boundLibraryId = await _store.GetMetaAsync(
                SyncMetaKeys.LibraryId, cancellationToken).ConfigureAwait(false);
            // Whole-database copy (M14): our DeviceId already
            // appears in this library's history but this install
            // was never bound to it — joining as-is would write
            // as the copied device.
            var conflict = !string.Equals(
                    boundLibraryId, marker.LibraryId, StringComparison.Ordinal)
                && (shardDeviceIds.Contains(deviceId)
                    || (manifest is not null
                        && (manifest.Descriptors.Any(d => d.DeviceId == deviceId)
                            || manifest.Tombstones.Any(t => t.DeviceId == deviceId)
                            || manifest.Conflicts.Any(c => c.LoserDeviceId == deviceId))));
            return new SyncJoinAssessment(
                SyncJoinCase.SameKeyMerge, inventory, marker.Mode,
                remoteEntries, conflict);
        }

        return new SyncJoinAssessment(
            inventory.IsEmptyBook
                ? SyncJoinCase.EmptyBookJoin
                : SyncJoinCase.DifferentKeyRefused,
            inventory, marker.Mode, remoteEntries, false);
    }

    /// <summary>
    /// Empty-book join (freeze 3 case 2): unwrap the library
    /// key with the library password, replace local meta,
    /// bind, and run the first round — pull the library while
    /// the empty book's retained templates/categories/settings
    /// upload and merge. A wrong password changes nothing.
    /// </summary>
    public async Task<SyncResult> JoinEmptyBookAsync(
        string libraryPassword,
        string? serverBindingFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(libraryPassword);
        var read = new JoinRead();
        var assessment = await AssessJoinCoreAsync(read, cancellationToken).ConfigureAwait(false);
        if (assessment.Case != SyncJoinCase.EmptyBookJoin)
        {
            return new SyncResult(OutcomeFor(assessment.Case), Detail: assessment.Detail);
        }

        var (marker, material, record, failure) =
            await ReadLibraryMaterialAsync(cancellationToken, read).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var adopted = await _session.AdoptRemoteKeyMaterialAsync(
            record!, libraryPassword, marker!.KeyFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (adopted != DiaryKeyAdoptionResult.Adopted)
        {
            return AdoptionFailure(adopted);
        }

        return await FinishJoinAsync(
            marker, material!, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Reads marker + key material for a join; failure carries the honest stop.</summary>
    private async Task<(
        SyncLibraryMarker? Marker,
        SyncKeyMaterial? Material,
        DiaryEncryptionMetaRecord? Record,
        SyncResult? Failure)> ReadLibraryMaterialAsync(
        CancellationToken cancellationToken, JoinRead? read = null)
    {
        var marker = read?.Marker ?? await _transport.ReadLibraryMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (marker is not null && !SyncManifest.SupportsSchema(marker.SchemaVersion))
            return (null, null, null, new SyncResult(SyncOutcome.UpgradeRequired));
        var material = read?.Material;
        if (marker is not null && material is null)
        {
            var deviceId = await _store.EnsureDeviceIdAsync(
                _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
            var (view, _, _) = await ReadRemoteViewAsync(
                marker, deviceId, cancellationToken).ConfigureAwait(false);
            if (view is not null && !SyncManifest.SupportsSchema(view.SchemaVersion))
                return (null, null, null, new SyncResult(SyncOutcome.UpgradeRequired));
            material = view?.KeyMaterial;
        }

        if (marker is null || material is null)
        {
            return (null, null, null, new SyncResult(
                SyncOutcome.LibraryInconsistent,
                Detail: "服务端同步库缺少密钥材料，无法加入。"));
        }

        var record = MetaRecordFrom(material);
        if (record is null)
        {
            return (null, null, null, new SyncResult(
                SyncOutcome.LibraryInconsistent,
                Detail: "服务端密钥材料格式不受支持。"));
        }

        return (marker, material, record, null);
    }

    private static SyncResult AdoptionFailure(DiaryKeyAdoptionResult adopted) =>
        adopted switch
        {
            DiaryKeyAdoptionResult.WrongPassword => new SyncResult(
                SyncOutcome.WrongLibraryPassword,
                Detail: "该库口令不正确，两边数据均未改动。"),
            DiaryKeyAdoptionResult.NotUnlocked => new SyncResult(
                SyncOutcome.LockedPaused,
                Detail: "本机日记本已上锁，请先解锁本机日记本再加入同步。"),
            _ => new SyncResult(
                SyncOutcome.KeyMismatch,
                Detail: "密钥材料与同步库标记不一致，已停止加入。"),
        };

    /// <summary>Bind + generation bookkeeping + first round, shared by both join arms.</summary>
    private async Task<SyncResult> FinishJoinAsync(
        SyncLibraryMarker marker,
        SyncKeyMaterial material,
        string? serverBindingFingerprint,
        CancellationToken cancellationToken)
    {
        await BindAsync(marker, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.WrappedKeyGeneration,
            material.WrappedKeyGeneration.ToString(CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        await ClearKeyMaterialFlagsAsync(cancellationToken).ConfigureAwait(false);
        return await SyncAsync(SyncTrigger.Manual, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Same-key merge (freeze 3 case 3), regenerating a copied DeviceId first.</summary>
    public async Task<SyncResult> MergeSameKeyAsync(
        string? serverBindingFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        var assessment = await AssessJoinAsync(cancellationToken).ConfigureAwait(false);
        if (assessment.Case != SyncJoinCase.SameKeyMerge)
        {
            return new SyncResult(OutcomeFor(assessment.Case), Detail: assessment.Detail);
        }

        if (assessment.DeviceIdConflict)
        {
            await RegenerateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        }

        var adopt = await AdoptLibraryBindingAsync(
            serverBindingFingerprint, cancellationToken).ConfigureAwait(false);
        if (adopt.Outcome != SyncOutcome.Completed)
        {
            return adopt;
        }

        return await SyncAsync(SyncTrigger.Manual, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 异钥三选一「导出后清空本地加入」的后半步 (the caller
    /// exports first): verify the library password FIRST (a
    /// wrong password must never cost the local book), then
    /// clear every syncable local object and adopt the library
    /// key. The local book does NOT need to be unlocked — it
    /// is being discarded, and requiring its unlock dead-ended
    /// this flow with a bare "locked" after export + password
    /// entry (Mac, 2026-12-19: local book present but locked,
    /// e.g. auto-locked while the wizard was open).
    /// </summary>
    public async Task<SyncResult> ClearLocalAndJoinAsync(
        string libraryPassword,
        string? serverBindingFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(libraryPassword);
        var (marker, material, record, failure) =
            await ReadLibraryMaterialAsync(cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var verified = await _session.VerifyRemoteKeyMaterialAsync(
            record!, libraryPassword, marker!.KeyFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (verified != DiaryKeyAdoptionResult.Adopted)
        {
            return AdoptionFailure(verified);
        }

        await _store.ClearLocalLibraryAsync(cancellationToken).ConfigureAwait(false);
        var adopted = await _session
            .AdoptRemoteKeyMaterialReplacingLocalBookAsync(
                record!, libraryPassword, marker.KeyFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (adopted != DiaryKeyAdoptionResult.Adopted)
        {
            return AdoptionFailure(adopted);
        }

        return await FinishJoinAsync(
            marker, material!, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 异钥三选一「清空服务端以本地为准」: recursively delete
    /// the whole <c>shiguang-sync/</c> tree, drop the local
    /// binding, and initialize afresh from this device. The UI
    /// gates this behind the typed-phrase confirmation; other
    /// devices lose their sync source (their local diaries are
    /// untouched).
    /// </summary>
    public async Task<SyncResult> WipeServerAndInitializeAsync(
        string mode = SyncMode.Central,
        string? serverBindingFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_session.IsUnlocked)
        {
            return new SyncResult(SyncOutcome.LockedPaused);
        }

        var gate = await CheckEncryptionGateAsync(cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        await DeleteTreeAsync(SyncLayout.Root, cancellationToken).ConfigureAwait(false);
        foreach (var key in new[]
                 {
                     SyncMetaKeys.LibraryId, SyncMetaKeys.Mode,
                     SyncMetaKeys.KeyFingerprint, SyncMetaKeys.ManifestWatermark,
                     SyncMetaKeys.TombstoneHorizon, "pendingExpiredHorizon",
                     SyncMetaKeys.WrappedKeyGeneration,
                 })
        {
            await _store.SetMetaAsync(key, null, cancellationToken).ConfigureAwait(false);
        }

        await ClearKeyMaterialFlagsAsync(cancellationToken).ConfigureAwait(false);
        // Baselines point at the wiped library; clear them so
        // the fresh initialization uploads everything. SyncState
        // rows are rebuilt by the baseline scan.
        await _store.ClearSyncBaselinesAsync(cancellationToken).ConfigureAwait(false);
        return await InitializeLibraryAsync(
            mode, serverBindingFingerprint, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 改口令后旧设备对齐 (freeze 3): verify the new password
    /// against the manifest's newer key material and replace
    /// the local meta. Also the concurrent-change conflict
    /// path: the winning material is what the manifest carries,
    /// so re-confirming with the winning password is exactly
    /// this call — never an automatic adjudication.
    /// </summary>
    public async Task<SyncResult> AlignPasswordAsync(
        string newPassword, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newPassword);
        if (!_session.IsUnlocked)
        {
            return new SyncResult(SyncOutcome.LockedPaused);
        }

        var marker = await _transport.ReadLibraryMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (marker is not null && !SyncManifest.SupportsSchema(marker.SchemaVersion))
            return new SyncResult(SyncOutcome.UpgradeRequired);
        SyncKeyMaterial? material = null;
        if (marker is not null)
        {
            var deviceId = await _store.EnsureDeviceIdAsync(
                _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
            var (view, _, _) = await ReadRemoteViewAsync(
                marker, deviceId, cancellationToken).ConfigureAwait(false);
            if (view is not null && !SyncManifest.SupportsSchema(view.SchemaVersion))
                return new SyncResult(SyncOutcome.UpgradeRequired);
            material = view?.KeyMaterial;
        }

        if (material is null)
        {
            return new SyncResult(SyncOutcome.LibraryInconsistent,
                Detail: "服务端没有可对齐的密钥材料。");
        }

        var record = MetaRecordFrom(material);
        if (record is null)
        {
            return new SyncResult(SyncOutcome.LibraryInconsistent,
                Detail: "服务端密钥材料格式不受支持。");
        }

        var aligned = await _session.AlignKeyMaterialAsync(
            record, newPassword, cancellationToken).ConfigureAwait(false);
        if (aligned != DiaryKeyAdoptionResult.Adopted)
        {
            return new SyncResult(
                aligned == DiaryKeyAdoptionResult.WrongPassword
                    ? SyncOutcome.WrongLibraryPassword
                    : SyncOutcome.KeyMismatch,
                Detail: aligned == DiaryKeyAdoptionResult.WrongPassword
                    ? "新口令不正确，本机口令未改动。"
                    : "该材料不属于本机日记，已停止对齐。");
        }

        await _store.SetMetaAsync(SyncMetaKeys.WrappedKeyGeneration,
            material.WrappedKeyGeneration.ToString(CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        await ClearKeyMaterialFlagsAsync(cancellationToken).ConfigureAwait(false);
        return new SyncResult(SyncOutcome.Completed);
    }

    /// <summary>
    /// Clock-skew hint (freeze 4): HEAD the library marker and
    /// compare the server Date with the local clock. Persisted
    /// for the status page; adjudication never reads it.
    /// </summary>
    public async Task<TimeSpan?> MeasureClockSkewAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Hint only, but it used to cost one HEAD after
            // every successful round. Hourly is plenty for a
            // status-page skew warning.
            var lastMeasured = ParseMetaTime(await _store.GetMetaAsync(
                "clockSkewMeasuredAtUtc", cancellationToken)
                .ConfigureAwait(false));
            if (lastMeasured is { } measuredAt
                && Now - measuredAt < TimeSpan.FromHours(1))
            {
                return null;
            }

            await _store.SetMetaAsync("clockSkewMeasuredAtUtc",
                Now.ToString("O"), cancellationToken).ConfigureAwait(false);
            var head = await _client.HeadAsync(
                SyncLayout.LibraryMarkerPath, cancellationToken).ConfigureAwait(false);
            if (head.ServerDate is not { } serverDate)
            {
                return null;
            }

            var skew = Now - serverDate;
            await _store.SetMetaAsync(SyncMetaKeys.ClockSkewMinutes,
                ((long)Math.Round(skew.TotalMinutes)).ToString(
                    CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            return skew;
        }
        catch (WebDavSyncException)
        {
            return null; // hint only; the round itself reports real failures
        }
    }

    private async Task DeleteTreeAsync(string path, CancellationToken cancellationToken)
    {
        IReadOnlyList<WebDavResourceEntry> children;
        try
        {
            children = await _client.ListAsync(path, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return;
        }

        foreach (var child in children)
        {
            var childPath = path + "/" + child.Name;
            if (child.IsCollection)
            {
                await DeleteTreeAsync(childPath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DeleteIgnoringMissingAsync(childPath, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await DeleteIgnoringMissingAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteIgnoringMissingAsync(
        string path, CancellationToken cancellationToken)
    {
        try
        {
            await _client.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
        }
    }

    private async Task RegenerateDeviceIdAsync(CancellationToken cancellationToken)
    {
        await _store.SetMetaAsync(SyncMetaKeys.DeviceId, null, cancellationToken)
            .ConfigureAwait(false);
        var copyPath = Path.Combine(
            _options.NoBackupDirectory, "sync-device-id.txt");
        try
        {
            File.Delete(copyPath);
        }
        catch (IOException)
        {
            // EnsureDeviceId treats an unreadable/mismatched copy
            // as regeneration anyway once the meta is cleared.
        }

        await _store.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
    }

    private async Task ClearKeyMaterialFlagsAsync(CancellationToken cancellationToken)
    {
        await _store.SetMetaAsync(SyncMetaKeys.PasswordChangedElsewhere, null,
            cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialConflict, null,
            cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.RemoteKeyGenerationSeen, null,
            cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Tier-agnostic remote read for join/alignment flows:
    /// central returns the manifest, sharded returns the S4
    /// merged view plus the shard owner ids (copied-DeviceId
    /// detection). No HMAC trust is assumed by callers here —
    /// same contract as <see cref="AssessJoinAsync"/>.
    /// </summary>
    private async Task<(SyncManifest? View, RemoteManifest? Predecessor,
        IReadOnlyList<string> ShardDeviceIds)> ReadRemoteViewAsync(
        SyncLibraryMarker marker, string deviceId, CancellationToken cancellationToken)
    {
        (SyncManifest? View, RemoteManifest? Predecessor,
            IReadOnlyList<string> ShardDeviceIds) result;
        if (marker.Mode == SyncMode.Sharded)
        {
            var shardSet = await _shardedTransport.ReadAllAsync(
                deviceId, cancellationToken).ConfigureAwait(false);
            result = (shardSet.Merged, shardSet.OwnShard,
                shardSet.Shards.Select(s => s.Manifest.ShardDeviceId!).ToList());
        }
        else
        {
            var remote = await _transport.ReadAsync(cancellationToken)
                .ConfigureAwait(false);
            result = (remote?.Manifest, remote, []);
        }

        return result;
    }

    private static DiaryEncryptionMetaRecord? MetaRecordFrom(SyncKeyMaterial material)
    {
        try
        {
            var changedAt = SyncCanonicalPayloads.ParseTimestamp(material.ChangedAt);
            return new DiaryEncryptionMetaRecord(
                material.FormatVersion,
                material.KeyVersion,
                material.KdfParameters,
                Convert.FromBase64String(material.WrappedDiaryKey),
                Convert.FromBase64String(material.VerificationBlob),
                changedAt,
                changedAt);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static SyncOutcome OutcomeFor(SyncJoinCase joinCase) => joinCase switch
    {
        SyncJoinCase.Locked => SyncOutcome.LockedPaused,
        SyncJoinCase.EncryptionGateBlocked => SyncOutcome.EncryptionGateBlocked,
        SyncJoinCase.DifferentKeyRefused => SyncOutcome.KeyMismatch,
        SyncJoinCase.Initialize => SyncOutcome.NotInitialized,
        SyncJoinCase.UpgradeRequired => SyncOutcome.UpgradeRequired,
        _ => SyncOutcome.Failed,
    };
}
