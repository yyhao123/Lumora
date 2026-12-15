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
}

/// <summary>Everything the join wizard renders for one assessment.</summary>
public sealed record SyncJoinAssessment(
    SyncJoinCase Case,
    SyncLocalInventory Inventory,
    string? Mode,
    int? RemoteEntryCount,
    bool DeviceIdConflict,
    string? Detail = null);

/// <summary>Conflict adjudication choices (visual spec 11: 保留本机/对方/副本，mapped by the UI).</summary>
public enum SyncConflictResolution
{
    /// <summary>Keep the current (winning) version; the loser stays in the resolved record.</summary>
    KeepCurrent,

    /// <summary>Restore the loser as a new version on top of the winner and push it (freeze 4).</summary>
    KeepLoser,

    /// <summary>Save the loser as a copy under a fresh id, decrypted and re-encrypted (never a copied envelope).</summary>
    SaveLoserAsCopy,
}

/// <summary>One conflict with both versions' display material (titles plaintext, bodies decrypted locally on demand).</summary>
public sealed record SyncConflictDetail(
    SyncConflictRecord Conflict,
    string? LoserTitle,
    string? LoserSummary,
    string? WinnerSummary,
    bool IsTombstoneTerminal,
    bool LoserIsThisDevice,
    bool CanRestoreLoser);

/// <summary>
/// B3 engine surface: join four-way flow, server wipe,
/// password alignment, conflict adjudication and clock-skew
/// measurement. The wizard/settings UI (B3) drives these; the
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
    public async Task<SyncJoinAssessment> AssessJoinAsync(
        CancellationToken cancellationToken = default)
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

        var deviceIdForRead = await _store.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
        var (manifest, _, shardDeviceIds) = await ReadRemoteViewAsync(
            marker, deviceIdForRead, cancellationToken).ConfigureAwait(false);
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
        var assessment = await AssessJoinAsync(cancellationToken).ConfigureAwait(false);
        if (assessment.Case != SyncJoinCase.EmptyBookJoin)
        {
            return new SyncResult(OutcomeFor(assessment.Case), Detail: assessment.Detail);
        }

        var marker = await _transport.ReadLibraryMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        SyncKeyMaterial? material = null;
        if (marker is not null)
        {
            var deviceId = await _store.EnsureDeviceIdAsync(
                _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
            var (view, _, _) = await ReadRemoteViewAsync(
                marker, deviceId, cancellationToken).ConfigureAwait(false);
            material = view?.KeyMaterial;
        }

        if (marker is null || material is null)
        {
            return new SyncResult(SyncOutcome.LibraryInconsistent,
                Detail: "服务端同步库缺少密钥材料，无法加入。");
        }

        var record = MetaRecordFrom(material);
        if (record is null)
        {
            return new SyncResult(SyncOutcome.LibraryInconsistent,
                Detail: "服务端密钥材料格式不受支持。");
        }

        var adopted = await _session.AdoptRemoteKeyMaterialAsync(
            record, libraryPassword, marker.KeyFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (adopted != DiaryKeyAdoptionResult.Adopted)
        {
            return new SyncResult(
                adopted == DiaryKeyAdoptionResult.WrongPassword
                    ? SyncOutcome.WrongLibraryPassword
                    : SyncOutcome.KeyMismatch,
                Detail: adopted == DiaryKeyAdoptionResult.WrongPassword
                    ? "该库口令不正确，两边数据均未改动。"
                    : "密钥材料与同步库标记不一致，已停止加入。");
        }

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
    /// exports first): clear every syncable local object, then
    /// join as an empty book.
    /// </summary>
    public async Task<SyncResult> ClearLocalAndJoinAsync(
        string libraryPassword,
        string? serverBindingFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_session.IsUnlocked)
        {
            return new SyncResult(SyncOutcome.LockedPaused);
        }

        await _store.ClearLocalLibraryAsync(cancellationToken).ConfigureAwait(false);
        return await JoinEmptyBookAsync(
            libraryPassword, serverBindingFingerprint, cancellationToken)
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
        SyncKeyMaterial? material = null;
        if (marker is not null)
        {
            var deviceId = await _store.EnsureDeviceIdAsync(
                _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
            var (view, _, _) = await ReadRemoteViewAsync(
                marker, deviceId, cancellationToken).ConfigureAwait(false);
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

    // ---- conflict adjudication ----

    /// <summary>Conflict list with loser/winner summaries decrypted locally (titles render without decrypting).</summary>
    public async Task<IReadOnlyList<SyncConflictDetail>> GetConflictDetailsAsync(
        CancellationToken cancellationToken = default)
    {
        var conflicts = await _store.LoadConflictsAsync(cancellationToken)
            .ConfigureAwait(false);
        var tombstones = (await _store.LoadTombstonesAsync(cancellationToken)
            .ConfigureAwait(false))
            .Select(t => (t.ObjectType, t.ObjectId)).ToHashSet();
        var deviceId = await _store.GetMetaAsync(
            SyncMetaKeys.DeviceId, cancellationToken).ConfigureAwait(false);
        var details = new List<SyncConflictDetail>();
        foreach (var conflict in conflicts)
        {
            var terminal = tombstones.Contains((conflict.ObjectType, conflict.ObjectId));
            var loserSummary = await FetchSummaryAsync(
                conflict.ObjectType, conflict.ObjectId, conflict.LoserHash,
                conflict.LoserPayload, cancellationToken).ConfigureAwait(false);
            var winnerSummary = terminal
                ? null
                : await FetchSummaryAsync(
                    conflict.ObjectType, conflict.ObjectId, conflict.WinnerHash,
                    null, cancellationToken).ConfigureAwait(false);
            details.Add(new SyncConflictDetail(
                conflict,
                conflict.LoserTitle,
                loserSummary,
                winnerSummary,
                terminal,
                string.Equals(conflict.LoserDeviceId, deviceId, StringComparison.Ordinal),
                CanRestoreLoser: !terminal
                    && (conflict.ObjectType is SyncObjectType.Entry or SyncObjectType.Template
                        || conflict.LoserPayload is not null)));
        }

        return details;
    }

    /// <summary>Full loser body, decrypted locally on tap (visual spec 11 查看全文）.</summary>
    public async Task<string?> GetConflictLoserBodyAsync(
        SyncConflictRecord conflict, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        return await FetchBodyAsync(
            conflict.ObjectType, conflict.ObjectId, conflict.LoserHash,
            conflict.LoserPayload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Full winner body, decrypted locally on tap.</summary>
    public async Task<string?> GetConflictWinnerBodyAsync(
        SyncConflictRecord conflict, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        return await FetchBodyAsync(
            conflict.ObjectType, conflict.ObjectId, conflict.WinnerHash,
            null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adjudicates one conflict and records the resolution in
    /// the manifest (resolved key retained so no device
    /// re-reports it). KeepLoser/SaveLoserAsCopy change local
    /// content; the caller runs a sync round afterwards to push.
    /// </summary>
    public async Task<SyncResult> ResolveConflictAsync(
        SyncConflictRecord conflict,
        SyncConflictResolution resolution,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        if (!_session.IsUnlocked)
        {
            return new SyncResult(SyncOutcome.LockedPaused,
                PendingCount: await _store.PendingCountAsync(cancellationToken)
                    .ConfigureAwait(false));
        }

        var tombstones = (await _store.LoadTombstonesAsync(cancellationToken)
            .ConfigureAwait(false))
            .Select(t => (t.ObjectType, t.ObjectId)).ToHashSet();
        var terminal = tombstones.Contains((conflict.ObjectType, conflict.ObjectId));

        switch (resolution)
        {
            case SyncConflictResolution.KeepCurrent:
                break;
            case SyncConflictResolution.KeepLoser:
                if (terminal)
                {
                    // 彻底删除终局 (M9): the same id must never
                    // resurrect against its tombstone; 另存为新篇
                    // is the only recovery.
                    return new SyncResult(SyncOutcome.Failed,
                        Detail: "该篇已被彻底删除，只能另存为新篇。");
                }

                await RestoreLoserAsync(conflict, copy: false, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case SyncConflictResolution.SaveLoserAsCopy:
                if (conflict.ObjectType is not (SyncObjectType.Entry
                    or SyncObjectType.Template or SyncObjectType.Category))
                {
                    return new SyncResult(SyncOutcome.Failed,
                        Detail: "该类型不支持另存副本。");
                }

                await RestoreLoserAsync(conflict, copy: true, cancellationToken)
                    .ConfigureAwait(false);
                break;
        }

        await RecordResolutionAsync(conflict, cancellationToken).ConfigureAwait(false);
        await _store.RemoveConflictsAsync([conflict.Key], cancellationToken)
            .ConfigureAwait(false);
        return new SyncResult(SyncOutcome.Completed,
            PendingCount: await _store.PendingCountAsync(cancellationToken)
                .ConfigureAwait(false));
    }

    private async Task RestoreLoserAsync(
        SyncConflictRecord conflict, bool copy, CancellationToken cancellationToken)
    {
        var deviceId = await _store.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
        var targetId = copy
            ? Guid.NewGuid().ToString("D").ToLowerInvariant()
            : conflict.ObjectId;

        if (conflict.ObjectType is SyncObjectType.Entry or SyncObjectType.Template)
        {
            var sourceId = Guid.Parse(conflict.ObjectId);
            var path = conflict.ObjectType == SyncObjectType.Entry
                ? SyncLayout.EntryVersionPath(sourceId, conflict.LoserHash)
                : SyncLayout.TemplateVersionPath(sourceId, conflict.LoserHash);
            var downloaded = await _client.GetAsync(path, cancellationToken)
                .ConfigureAwait(false);
            var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            byte[] bytes;
            if (!copy)
            {
                // Verify before applying, exactly like a pull.
                var descriptor = new SyncObjectDescriptor
                {
                    ObjectType = conflict.ObjectType,
                    ObjectId = conflict.ObjectId,
                    SemanticHash = conflict.LoserHash,
                    DeviceId = conflict.LoserDeviceId,
                };
                var hashes = VerifyDownloadedPayload(descriptor, downloaded.Content);
                foreach (var hash in hashes)
                {
                    await FetchBlobAsync(hash, blobs, cancellationToken)
                        .ConfigureAwait(false);
                }

                bytes = downloaded.Content;
            }
            else
            {
                // Copy = decrypt under the old id, re-encrypt
                // under the new id (AAD binds the id; copying
                // the envelope string is forbidden, plan B3).
                bytes = conflict.ObjectType == SyncObjectType.Entry
                    ? await BuildEntryCopyAsync(
                        downloaded.Content, targetId, blobs, cancellationToken)
                        .ConfigureAwait(false)
                    : BuildTemplateCopy(downloaded.Content, targetId);
            }

            var applyDescriptor = new SyncObjectDescriptor
            {
                ObjectType = conflict.ObjectType,
                ObjectId = targetId,
                SemanticHash = copy ? "" : conflict.LoserHash,
                ParentHash = copy ? null : conflict.WinnerHash,
                DeviceId = deviceId,
            };
            await _store.ApplyResolutionObjectAsync(
                applyDescriptor, bytes, blobs, _session,
                baselineHash: copy ? null : conflict.WinnerHash,
                parentHash: copy ? null : conflict.WinnerHash,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // Small objects: the retained inline payload is the loser.
        if (conflict.LoserPayload is not { } payload)
        {
            throw new SyncIntegrityException(
                "该冲突的另一版本未保留载荷（旧版本产生），无法恢复，只能保留当前版本。");
        }

        var effectivePayload = payload;
        if (copy && conflict.ObjectType == SyncObjectType.Category)
        {
            var category = payload.Deserialize(SyncJsonContext.Default.SyncCategoryPayload)
                ?? throw new SyncIntegrityException("Category payload missing.");
            effectivePayload = JsonSerializer.SerializeToElement(
                category with { Id = targetId },
                SyncJsonContext.Default.SyncCategoryPayload);
        }

        var smallDescriptor = new SyncObjectDescriptor
        {
            ObjectType = conflict.ObjectType,
            ObjectId = targetId,
            SemanticHash = copy ? "" : conflict.LoserHash,
            ParentHash = copy ? null : conflict.WinnerHash,
            DeviceId = deviceId,
            Payload = effectivePayload,
        };
        if (!copy)
        {
            VerifySmallPayload(smallDescriptor);
        }

        await _store.ApplyResolutionObjectAsync(
            smallDescriptor, null,
            new Dictionary<string, byte[]>(), _session,
            baselineHash: copy ? null : conflict.WinnerHash,
            parentHash: copy ? null : conflict.WinnerHash,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> BuildEntryCopyAsync(
        byte[] loserBytes, string targetId,
        Dictionary<string, byte[]> blobs, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize(
                loserBytes, SyncJsonContext.Default.SyncEntryPayload)
            ?? throw new SyncIntegrityException("Entry payload is empty.");
        if (!SyncPayloadCrypto.IsAcceptable(payload.Encryption))
        {
            throw new SyncIntegrityException(
                "Refusing a non-encrypted entry payload (alg:\"none\").");
        }

        var plaintext = _session.DecryptContent(
            Guid.Parse(payload.Id), payload.ContentEnvelope);
        var now = SyncCanonicalPayloads.FormatTimestamp(Now);
        var copy = payload with
        {
            Id = targetId,
            ContentEnvelope = _session.EncryptContent(Guid.Parse(targetId), plaintext),
            CreatedAt = now,
            UpdatedAt = now,
            DeletedAt = null,
            IsPinned = false,
        };
        foreach (var attachment in copy.Attachments)
        {
            if (attachment.ContentHash is { } hash && !attachment.Missing)
            {
                await FetchBlobAsync(hash, blobs, cancellationToken).ConfigureAwait(false);
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(
            copy, SyncJsonContext.Default.SyncEntryPayload);
    }

    private byte[] BuildTemplateCopy(byte[] loserBytes, string targetId)
    {
        var payload = JsonSerializer.Deserialize(
                loserBytes, SyncJsonContext.Default.SyncTemplatePayload)
            ?? throw new SyncIntegrityException("Template payload is empty.");
        if (!SyncPayloadCrypto.IsAcceptable(payload.Encryption))
        {
            throw new SyncIntegrityException(
                "Refusing a non-encrypted template payload (alg:\"none\").");
        }

        var body = _session.DecryptContent(
            Guid.Parse(payload.Id), payload.ContentEnvelope);
        var now = SyncCanonicalPayloads.FormatTimestamp(Now);
        var copy = payload with
        {
            Id = targetId,
            ContentEnvelope = _session.EncryptContent(Guid.Parse(targetId), body),
            CreatedAt = now,
            UpdatedAt = now,
        };
        return JsonSerializer.SerializeToUtf8Bytes(
            copy, SyncJsonContext.Default.SyncTemplatePayload);
    }

    private async Task FetchBlobAsync(
        string hash, Dictionary<string, byte[]> blobs,
        CancellationToken cancellationToken)
    {
        if (await _store.ReadAttachmentBlobAsync(hash, cancellationToken)
                .ConfigureAwait(false) is { } local)
        {
            blobs[hash] = local;
            return;
        }

        try
        {
            var blob = await _client.GetAsync(
                SyncLayout.AttachmentPath(hash), cancellationToken).ConfigureAwait(false);
            if (!string.Equals(SyncKeyDerivation.Sha256Hex(blob.Content), hash,
                    StringComparison.Ordinal))
            {
                throw new SyncIntegrityException(
                    "Attachment blob hash mismatch; stopping adjudication.");
            }

            blobs[hash] = blob.Content;
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // Missing on the server too; the reference applies
            // without bytes, annotated like a pull.
        }
    }

    /// <summary>Writes the resolved key into the manifest (bounded conditional retry).</summary>
    private async Task RecordResolutionAsync(
        SyncConflictRecord conflict, CancellationToken cancellationToken)
    {
        var marker = await _transport.ReadLibraryMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (marker is null)
        {
            return; // never joined; local removal is enough
        }

        var deviceId = await _store.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
        for (var attempt = 0; attempt < _options.MaxConditionalRetries; attempt++)
        {
            // Central: view and predecessor are the one
            // manifest. Sharded: view is the merged shards,
            // predecessor is the own shard — the resolution
            // lands in the own shard's carry-forward copies and
            // merges by union on every other device (S4).
            SyncManifest manifest;
            RemoteManifest? predecessor;
            if (marker.Mode == SyncMode.Sharded)
            {
                var shardSet = await _shardedTransport.ReadAllAsync(
                    deviceId, cancellationToken).ConfigureAwait(false);
                if (shardSet.Merged is null)
                {
                    return;
                }

                var missingShards = await CheckKnownShardsAsync(
                    marker.LibraryId, shardSet, cancellationToken).ConfigureAwait(false);
                if (missingShards.Count > 0)
                {
                    throw new SyncIntegrityException(
                        "服务端分片列表不完整，结案记录已推迟。");
                }

                foreach (var shard in shardSet.Shards)
                {
                    var shardWatermark = await LoadShardWatermarkAsync(
                        marker.LibraryId, shard.Manifest.ShardDeviceId!,
                        cancellationToken).ConfigureAwait(false);
                    if (ValidateManifest(shard.Manifest, shard.FileBytes, shardWatermark)
                        is not ManifestAcceptance.Accepted)
                    {
                        throw new SyncIntegrityException(
                            "Shard integrity check failed; resolution not recorded.");
                    }
                }

                manifest = shardSet.Merged;
                predecessor = shardSet.OwnShard;
            }
            else
            {
                var remote = await _transport.ReadAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (remote is null)
                {
                    return;
                }

                manifest = remote.Manifest;
                predecessor = remote;
                var watermark = await LoadWatermarkAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (ValidateManifest(manifest, remote.FileBytes, watermark)
                    is not ManifestAcceptance.Accepted)
                {
                    throw new SyncIntegrityException(
                        "Manifest integrity check failed; resolution not recorded.");
                }
            }

            var conflicts = manifest.Conflicts
                .Where(c => c.Key != conflict.Key).ToList();
            var resolved = manifest.ResolvedConflicts.ToList();
            if (!resolved.Contains(conflict.Key))
            {
                resolved.Add(conflict.Key);
            }

            try
            {
                await WriteManifestAsync(
                    marker, predecessor, deviceId, manifest.Descriptors,
                    manifest.Tombstones,
                    conflicts, resolved, manifest.Extension,
                    manifest.TombstoneHorizon, manifest.KeyMaterial,
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (WebDavSyncException ex)
                when (ex.Kind == WebDavErrorKind.PreconditionFailed
                      || (marker.Mode == SyncMode.Sharded
                          && ex.Kind == WebDavErrorKind.ConditionalWriteIgnored))
            {
                // Another device committed first (central 412),
                // or a same-DeviceId writer raced the shard
                // read-back (sharded only): re-read and retry.
                // Central ConditionalWriteIgnored is the S6②
                // stop-sync signal and must never be retried
                // away here.
            }
        }

        throw new SyncIntegrityException(
            "Recording the resolution kept conflicting; try again.");
    }

    private async Task<string?> FetchSummaryAsync(
        string objectType, string objectId, string hash, JsonElement? inlinePayload,
        CancellationToken cancellationToken)
    {
        var body = await FetchBodyAsync(
            objectType, objectId, hash, inlinePayload, cancellationToken)
            .ConfigureAwait(false);
        if (body is null)
        {
            return null;
        }

        // Summary only: strip markup crudely; the full body is
        // one tap away and renders through the real pipeline.
        var plain = System.Net.WebUtility.HtmlDecode(
            System.Text.RegularExpressions.Regex.Replace(body, "<[^>]+>", " "))
            .Trim();
        return plain.Length <= 240 ? plain : plain[..240] + "…";
    }

    private async Task<string?> FetchBodyAsync(
        string objectType, string objectId, string hash, JsonElement? inlinePayload,
        CancellationToken cancellationToken)
    {
        try
        {
            switch (objectType)
            {
                case SyncObjectType.Entry:
                {
                    var id = Guid.Parse(objectId);
                    var bytes = (await _client.GetAsync(
                        SyncLayout.EntryVersionPath(id, hash), cancellationToken)
                        .ConfigureAwait(false)).Content;
                    var payload = JsonSerializer.Deserialize(
                        bytes, SyncJsonContext.Default.SyncEntryPayload);
                    return payload is null
                        ? null
                        : _session.DecryptContent(id, payload.ContentEnvelope);
                }
                case SyncObjectType.Template:
                {
                    var id = Guid.Parse(objectId);
                    var bytes = (await _client.GetAsync(
                        SyncLayout.TemplateVersionPath(id, hash), cancellationToken)
                        .ConfigureAwait(false)).Content;
                    var payload = JsonSerializer.Deserialize(
                        bytes, SyncJsonContext.Default.SyncTemplatePayload);
                    return payload is null
                        ? null
                        : _session.DecryptContent(id, payload.ContentEnvelope);
                }
                default:
                {
                    // Small objects have no body; the name/value
                    // is the display material.
                    if (inlinePayload is { ValueKind: JsonValueKind.Object } inline
                        && inline.TryGetProperty("name", out var name))
                    {
                        return name.GetString();
                    }

                    return null;
                }
            }
        }
        catch (Exception ex) when (ex is WebDavSyncException
                                   or System.Security.Cryptography.CryptographicException
                                   or FormatException or JsonException)
        {
            return null; // display material only; adjudication re-verifies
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
        if (marker.Mode == SyncMode.Sharded)
        {
            var shardSet = await _shardedTransport.ReadAllAsync(
                deviceId, cancellationToken).ConfigureAwait(false);
            return (shardSet.Merged, shardSet.OwnShard,
                shardSet.Shards.Select(s => s.Manifest.ShardDeviceId!).ToList());
        }

        var remote = await _transport.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (remote?.Manifest, remote, []);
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
        _ => SyncOutcome.Failed,
    };
}
