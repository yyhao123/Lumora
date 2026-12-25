using System.Diagnostics;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Sync;

namespace Shiguang.App.Services;

/// <summary>
/// Isolated remote path jail for V4 test mode.
/// Ensures EVERY WebDAV operation (including library.json, attachments, packs,
/// manifests, snapshots, and probes) stays strictly inside the dedicated test
/// root prefix and can never read or mutate formal <c>shiguang-sync/</c>,
/// <c>accounting/v2/</c>, or <c>vault/v1/</c> data.
/// </summary>
public sealed class ScopedV4TestWebDavClient : IWebDavClient
{
    private readonly IWebDavClient _inner;
    private readonly string _testRootPrefix;

    public ScopedV4TestWebDavClient(IWebDavClient inner, string testRootPrefix)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _testRootPrefix = ValidateAndNormalizePrefix(testRootPrefix);
        ServerBindingFingerprint = SyncKeyDerivation.Sha256Hex(
            System.Text.Encoding.UTF8.GetBytes($"{_inner.ServerBindingFingerprint}|v4-test|{_testRootPrefix}"));
    }

    public string TestRootPrefix => _testRootPrefix;

    public string ServerBindingFingerprint { get; }

    /// <summary>
    /// Validates a user-configured dedicated V4 test root prefix.
    /// Rejects empty values, path traversal, absolute URIs, and formal sync directories.
    /// </summary>
    public static string ValidateAndNormalizePrefix(string? rawPrefix)
    {
        if (string.IsNullOrWhiteSpace(rawPrefix))
        {
            throw new InvalidOperationException("V4 test remote root prefix must be configured.");
        }

        var trimmed = rawPrefix.Trim().Replace('\\', '/').Trim('/');
        if (trimmed.Length == 0
            || trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('?', StringComparison.Ordinal)
            || trimmed.Contains('#', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Invalid V4 test remote root prefix.");
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".." || s.Length == 0))
        {
            throw new InvalidOperationException("Invalid path segment in V4 test remote root prefix.");
        }

        var normalized = string.Join('/', segments);
        if (string.Equals(segments[0], SyncLayout.Root, StringComparison.OrdinalIgnoreCase)
            || string.Equals(segments[0], "accounting", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segments[0], "vault", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "V4 test remote root must be isolated from formal sync, accounting, and vault directories.");
        }

        return normalized;
    }

    private string JailPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return _testRootPrefix;
        }

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("://", StringComparison.Ordinal)
            || normalized.Split('/').Any(s => s is ".." or "."))
        {
            throw new InvalidOperationException("V4 test path escapes the dedicated test root.");
        }

        var full = $"{_testRootPrefix}/{normalized}";
        if (!full.StartsWith(_testRootPrefix + "/", StringComparison.Ordinal)
            && !string.Equals(full, _testRootPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("V4 test path escapes the dedicated test root.");
        }

        return full;
    }

    public Task<WebDavGetResult> GetBoundedAsync(
        string path, int maxBytes, CancellationToken cancellationToken = default) =>
        _inner.GetBoundedAsync(JailPath(path), maxBytes, cancellationToken);

    public Task<WebDavGetResult> GetAsync(
        string path, CancellationToken cancellationToken = default) =>
        _inner.GetAsync(JailPath(path), cancellationToken);

    public Task<WebDavPutResult> PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        WebDavWriteCondition condition,
        string? contentType = null,
        CancellationToken cancellationToken = default) =>
        _inner.PutAsync(JailPath(path), content, condition, contentType, cancellationToken);

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("V4 test mode forbids deleting remote objects.");

    public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default) =>
        _inner.CreateCollectionAsync(JailPath(path), cancellationToken);

    public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
        string path, CancellationToken cancellationToken = default) =>
        _inner.ListAsync(JailPath(path), cancellationToken);

    public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default) =>
        _inner.HeadAsync(JailPath(path), cancellationToken);
}

public enum V4TestSyncPhase
{
    Disabled,
    Idle,
    Running,
    Completed,
    PartialCompleted,
    WaitingForRetry,
    Cancelled,
    Locked,
    Error,
}

/// <summary>Real UI-facing state snapshot projected directly from <see cref="ContentSyncEngineV4"/>.</summary>
public sealed record V4TestSyncSnapshot(
    bool IsTestModeEnabled,
    V4TestSyncPhase Phase,
    bool IsRunning,
    string StageText,
    int CompletedItems,
    int? TotalItems,
    int RemainingItems,
    int MissingAttachments,
    long BytesUploaded,
    long BytesDownloaded,
    TimeSpan? RetryAfter,
    DateTimeOffset? LastFullSuccessAtUtc,
    string? ErrorMessage,
    string? NextActionHint,
    string? TestRootPrefix)
{
    public bool AllowsFullSuccessBadge =>
        Phase is V4TestSyncPhase.Completed or V4TestSyncPhase.Idle
        && MissingAttachments == 0
        && RemainingItems == 0
        && string.IsNullOrEmpty(ErrorMessage);

    public static V4TestSyncSnapshot Disabled { get; } = new(
        IsTestModeEnabled: false,
        Phase: V4TestSyncPhase.Disabled,
        IsRunning: false,
        StageText: string.Empty,
        CompletedItems: 0,
        TotalItems: null,
        RemainingItems: 0,
        MissingAttachments: 0,
        BytesUploaded: 0,
        BytesDownloaded: 0,
        RetryAfter: null,
        LastFullSuccessAtUtc: null,
        ErrorMessage: null,
        NextActionHint: null,
        TestRootPrefix: null);
}

/// <summary>
/// Configuration bundle for one strictly isolated V4 test session.
/// Constructed only with dedicated test database/staging/root values —
/// never inherits formal user sync configuration or credentials.
/// </summary>
public sealed record V4TestSyncBinding(
    string TestRootPrefix,
    string TestNoBackupDirectory,
    ISyncLocalStore TestLocalStore,
    ISyncV4LocalStore TestV4Store,
    IDiaryEncryptionSession TestSession,
    IWebDavClient RawTestClient,
    WebDavCollectionCache? CollectionCache = null);

/// <summary>
/// Coordinator for the opt-in, default-OFF V4 test sync entry in Settings.
/// Never auto-starts on page open or toggle, never touches formal sync routing,
/// accounting, or vault, and guards all callbacks against stale binding generations.
/// </summary>
public sealed class V4TestSyncService : IDisposable
{
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private readonly Func<V4TestSyncBinding?> _bindingProvider;
    private long _bindingGeneration = 1;
    private long _lastProgressTickMs;
    private CancellationTokenSource? _activeCts;
    private V4TestSyncSnapshot _snapshot = V4TestSyncSnapshot.Disabled;
    private DateTimeOffset? _lastFullSuccessAtUtc;
    private WebDavCollectionCache? _collectionCache;
    private string? _cachedBindingKey;

    public V4TestSyncService(
        Func<V4TestSyncBinding?> bindingProvider,
        TimeProvider? timeProvider = null,
        bool entryAvailable = false)
    {
        _bindingProvider = bindingProvider ?? throw new ArgumentNullException(nameof(bindingProvider));
        _timeProvider = timeProvider ?? TimeProvider.System;
        IsEntryAvailable = entryAvailable;
    }

    /// <summary>
    /// Whether the settings page may show the opt-in V4 test card.
    /// Defaults to false in release builds unless explicitly opted in.
    /// </summary>
    public bool IsEntryAvailable { get; }

    public bool IsTestModeEnabled
    {
        get
        {
            lock (_stateLock)
            {
                return _snapshot.IsTestModeEnabled;
            }
        }
    }

    public V4TestSyncSnapshot Snapshot
    {
        get
        {
            lock (_stateLock)
            {
                return _snapshot;
            }
        }
    }

    public event EventHandler<V4TestSyncSnapshot>? SnapshotChanged;

    /// <summary>
    /// Enables or disables V4 test mode. Does NOT probe, initialize, or upload anything.
    /// Disabling cancels any active test round while preserving recoverable local test state.
    /// </summary>
    public void SetTestModeEnabled(bool enabled)
    {
        if (!enabled)
        {
            Cancel();
            UpdateSnapshot(_ => V4TestSyncSnapshot.Disabled with
            {
                LastFullSuccessAtUtc = _lastFullSuccessAtUtc,
            });
            return;
        }

        var prefix = TryGetConfiguredPrefix();
        UpdateSnapshot(prev => new V4TestSyncSnapshot(
            IsTestModeEnabled: true,
            Phase: V4TestSyncPhase.Idle,
            IsRunning: false,
            StageText: "已开启独立测试模式，点击“开始测试同步”后才会连接。",
            CompletedItems: prev.CompletedItems,
            TotalItems: null,
            RemainingItems: prev.RemainingItems,
            MissingAttachments: prev.MissingAttachments,
            BytesUploaded: prev.BytesUploaded,
            BytesDownloaded: prev.BytesDownloaded,
            RetryAfter: null,
            LastFullSuccessAtUtc: _lastFullSuccessAtUtc,
            ErrorMessage: null,
            NextActionHint: null,
            TestRootPrefix: prefix));
    }

    /// <summary>Advances the binding generation and cancels any active run (lock/rebind/leave).</summary>
    public long AdvanceBindingGeneration()
    {
        var next = Interlocked.Increment(ref _bindingGeneration);
        Cancel();
        return next;
    }

    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _activeCts;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task<V4TestSyncSnapshot> RetryAsync(CancellationToken cancellationToken = default) =>
        StartAsync(cancellationToken);

    /// <summary>
    /// Explicitly runs one manual V4 test sync round inside the isolated test root.
    /// Single-flight guarded: duplicate taps while running are ignored.
    /// </summary>
    public async Task<V4TestSyncSnapshot> StartAsync(CancellationToken cancellationToken = default)
    {
        if (!IsTestModeEnabled)
        {
            return Snapshot;
        }

        if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return Snapshot;
        }

        var myGen = Interlocked.Read(ref _bindingGeneration);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_stateLock)
        {
            _activeCts = linkedCts;
        }

        try
        {
            V4TestSyncBinding? binding;
            try
            {
                binding = _bindingProvider();
            }
            catch (Exception ex)
            {
                return SetError(myGen, "测试配置不完整或隔离校验未通过。", ex.Message, null);
            }

            if (binding is null)
            {
                return SetError(
                    myGen,
                    "尚未配置独立的 V4 测试目录。",
                    "请先设置与正式同步完全隔离的测试目录与测试库后再开始。",
                    null);
            }

            ScopedV4TestWebDavClient jailedClient;
            try
            {
                jailedClient = new ScopedV4TestWebDavClient(binding.RawTestClient, binding.TestRootPrefix);
            }
            catch (Exception ex)
            {
                return SetError(
                    myGen,
                    "测试目录未通过隔离检查，已阻止写入。",
                    "请指定一个独立的空目录（不能与正式同步目录相同）。",
                    binding.TestRootPrefix,
                    ex.Message);
            }

            if (!binding.TestSession.IsUnlocked)
            {
                return UpdateForGen(myGen, prev => prev with
                {
                    Phase = V4TestSyncPhase.Locked,
                    IsRunning = false,
                    StageText = "已暂停，请先解锁测试库。",
                    ErrorMessage = "测试库当前处于锁定状态。",
                    NextActionHint = "解锁后点击继续或重试。",
                    TestRootPrefix = jailedClient.TestRootPrefix,
                });
            }

            UpdateForGen(myGen, _ => new V4TestSyncSnapshot(
                IsTestModeEnabled: true,
                Phase: V4TestSyncPhase.Running,
                IsRunning: true,
                StageText: "正在检查测试目录...",
                CompletedItems: 0,
                TotalItems: null,
                RemainingItems: 0,
                MissingAttachments: 0,
                BytesUploaded: 0,
                BytesDownloaded: 0,
                RetryAfter: null,
                LastFullSuccessAtUtc: _lastFullSuccessAtUtc,
                ErrorMessage: null,
                NextActionHint: null,
                TestRootPrefix: jailedClient.TestRootPrefix));

            if (binding.CollectionCache is { } providedCache)
            {
                _collectionCache = providedCache;
                _cachedBindingKey = jailedClient.ServerBindingFingerprint;
            }
            else if (_collectionCache is null || !string.Equals(_cachedBindingKey, jailedClient.ServerBindingFingerprint, StringComparison.Ordinal))
            {
                _collectionCache = new WebDavCollectionCache(jailedClient.ServerBindingFingerprint);
                _cachedBindingKey = jailedClient.ServerBindingFingerprint;
            }

            var options = new ContentSyncV4Options
            {
                NoBackupDirectory = binding.TestNoBackupDirectory,
                BindingGeneration = myGen,
                GetCurrentBindingGeneration = () => Interlocked.Read(ref _bindingGeneration),
                CollectionCache = _collectionCache,
                ProgressCallback = p => OnEngineProgress(myGen, jailedClient.TestRootPrefix, p),
            };

            var engine = new ContentSyncEngineV4(
                jailedClient,
                binding.TestLocalStore,
                binding.TestV4Store,
                binding.TestSession,
                options);

            // Check if dedicated test root already has a valid V4 marker.
            var manifestTransport = new ManifestDeltaTransportV4(jailedClient, options.ManifestLimits, _collectionCache);
            ContentV4LibraryMarker? existingMarker;
            try
            {
                existingMarker = await manifestTransport.ReadLibraryMarkerAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (ManifestDeltaException)
            {
                return SetError(
                    myGen,
                    "测试目录包含不兼容的旧库或损坏标记。",
                    "请更换一个全新的空测试目录，原数据不会被修改。",
                    jailedClient.TestRootPrefix);
            }

            if (existingMarker is null)
            {
                // Refuse non-empty foreign directory before creating anything.
                try
                {
                    var rootChildren = await jailedClient.ListAsync("", linkedCts.Token).ConfigureAwait(false);
                    if (rootChildren.Count > 0)
                    {
                        return SetError(
                            myGen,
                            "测试目录不是空的，已停止初始化。",
                            "请选择一个全新的空目录作为 V4 测试根目录。",
                            jailedClient.TestRootPrefix);
                    }
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    // Missing empty test root is safe to create.
                }

                await jailedClient.CreateCollectionAsync("", linkedCts.Token).ConfigureAwait(false);
                var initRes = await engine.InitializeLibraryAsync(cancellationToken: linkedCts.Token).ConfigureAwait(false);
                if (initRes.Outcome != ContentSyncV4Outcome.Completed)
                {
                    return ApplyEngineResult(myGen, jailedClient.TestRootPrefix, initRes);
                }
            }

            var result = await engine.SyncRoundAsync(linkedCts.Token).ConfigureAwait(false);
            return ApplyEngineResult(myGen, jailedClient.TestRootPrefix, result);
        }
        catch (OperationCanceledException)
        {
            return UpdateForGen(myGen, prev => prev with
            {
                Phase = V4TestSyncPhase.Cancelled,
                IsRunning = false,
                StageText = "已取消，未完成内容会在下次继续。",
                ErrorMessage = null,
                NextActionHint = "点击“继续/重试”可从断点恢复。",
            });
        }
        catch (Exception ex)
        {
            return SetError(
                myGen,
                "测试同步暂时无法完成。",
                "请检查网络连接或测试目录设置后重试。",
                TryGetConfiguredPrefix(),
                ex.GetType().Name);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeCts, linkedCts))
                {
                    _activeCts = null;
                }
            }

            _runGate.Release();
        }
    }

    private void OnEngineProgress(long expectedGen, string prefix, ContentSyncV4Progress progress)
    {
        var nowMs = Environment.TickCount64;
        var isTerminal = progress.Stage is "done" or "partial";
        if (!isTerminal && nowMs - Interlocked.Read(ref _lastProgressTickMs) < 100)
        {
            return;
        }

        Interlocked.Exchange(ref _lastProgressTickMs, nowMs);
        UpdateForGen(expectedGen, prev => prev with
        {
            StageText = progress.Stage switch
            {
                "partial" => progress.MissingAttachments > 0
                    ? $"还有 {progress.MissingAttachments} 个附件未上传，补回文件后可重试"
                    : $"还有 {progress.RemainingItems} 项未完成，可稍后重试",
                "done" => "本轮测试同步已完成",
                _ => "正在同步测试数据...",
            },
            CompletedItems = progress.CompletedItems,
            TotalItems = progress.TotalItems,
            RemainingItems = progress.RemainingItems,
            MissingAttachments = progress.MissingAttachments,
            BytesUploaded = progress.BytesUploaded,
            BytesDownloaded = progress.BytesDownloaded,
            RetryAfter = progress.RetryAfter,
            TestRootPrefix = prefix,
        });
    }

    private V4TestSyncSnapshot ApplyEngineResult(long expectedGen, string prefix, ContentSyncV4Result result)
    {
        var m = result.Metrics;
        var completed = m.PushedCount + m.PulledCount + m.TombstonesApplied;
        var remaining = m.RemainingDirtyCount + m.PendingApplyCount;
        var missing = m.MissingAttachmentFileCount;

        if (result.IsFullSuccess)
        {
            _lastFullSuccessAtUtc = _timeProvider.GetUtcNow();
            return UpdateForGen(expectedGen, _ => new V4TestSyncSnapshot(
                IsTestModeEnabled: true,
                Phase: V4TestSyncPhase.Completed,
                IsRunning: false,
                StageText: result.Outcome == ContentSyncV4Outcome.NoChange
                    ? "没有新的改动，测试数据已同步"
                    : "测试同步全部完成",
                CompletedItems: completed,
                TotalItems: null,
                RemainingItems: 0,
                MissingAttachments: 0,
                BytesUploaded: m.BytesUploaded,
                BytesDownloaded: m.BytesDownloaded,
                RetryAfter: null,
                LastFullSuccessAtUtc: _lastFullSuccessAtUtc,
                ErrorMessage: null,
                NextActionHint: null,
                TestRootPrefix: prefix));
        }

        return result.Outcome switch
        {
            ContentSyncV4Outcome.PartialCompleted => UpdateForGen(expectedGen, _ => new V4TestSyncSnapshot(
                IsTestModeEnabled: true,
                Phase: V4TestSyncPhase.PartialCompleted,
                IsRunning: false,
                StageText: missing > 0
                    ? $"还有 {missing} 个附件未上传，补回文件后可重试"
                    : $"还有 {remaining} 项尚未同步完成",
                CompletedItems: completed,
                TotalItems: null,
                RemainingItems: remaining,
                MissingAttachments: missing,
                BytesUploaded: m.BytesUploaded,
                BytesDownloaded: m.BytesDownloaded,
                RetryAfter: null,
                LastFullSuccessAtUtc: _lastFullSuccessAtUtc,
                ErrorMessage: missing > 0
                    ? $"还有 {missing} 个附件未上传，补回文件后可重试"
                    : "部分内容尚未上传完成",
                NextActionHint: missing > 0 ? "补回缺失的附件文件后点击重试。" : "点击重试继续同步剩余内容。",
                TestRootPrefix: prefix)),

            ContentSyncV4Outcome.WaitingForBudget => UpdateForGen(expectedGen, prev => prev with
            {
                Phase = V4TestSyncPhase.WaitingForRetry,
                IsRunning = false,
                StageText = "已达到请求频率保护，稍后可继续重试。",
                CompletedItems = completed,
                RemainingItems = remaining,
                MissingAttachments = missing,
                BytesUploaded = m.BytesUploaded,
                BytesDownloaded = m.BytesDownloaded,
                RetryAfter = TimeSpan.FromMinutes(1),
                ErrorMessage = "云盘暂时限流或已达本机保护上限。",
                NextActionHint = "请稍等片刻后点击继续或重试。",
                TestRootPrefix = prefix,
            }),

            ContentSyncV4Outcome.RetryableError => UpdateForGen(expectedGen, prev => prev with
            {
                Phase = V4TestSyncPhase.WaitingForRetry,
                IsRunning = false,
                StageText = "网络波动，同步已暂停。",
                CompletedItems = completed,
                RemainingItems = remaining,
                MissingAttachments = missing,
                BytesUploaded = m.BytesUploaded,
                BytesDownloaded = m.BytesDownloaded,
                ErrorMessage = "连接云盘时出现临时问题。",
                NextActionHint = "恢复网络后点击重试即可从断点继续。",
                TestRootPrefix = prefix,
            }),

            ContentSyncV4Outcome.Cancelled => UpdateForGen(expectedGen, prev => prev with
            {
                Phase = V4TestSyncPhase.Cancelled,
                IsRunning = false,
                StageText = "已取消，未完成内容会在下次继续。",
                CompletedItems = completed,
                RemainingItems = remaining,
                MissingAttachments = missing,
                BytesUploaded = m.BytesUploaded,
                BytesDownloaded = m.BytesDownloaded,
                ErrorMessage = null,
                NextActionHint = "点击继续或重试。",
                TestRootPrefix = prefix,
            }),

            ContentSyncV4Outcome.LockedPaused => UpdateForGen(expectedGen, prev => prev with
            {
                Phase = V4TestSyncPhase.Locked,
                IsRunning = false,
                StageText = "已暂停，请先解锁测试库。",
                ErrorMessage = "测试库当前处于锁定状态。",
                NextActionHint = "解锁后点击继续或重试。",
                TestRootPrefix = prefix,
            }),

            _ => SetError(
                expectedGen,
                "同步已安全停止，未覆盖本地数据。",
                "请确认测试目录与密钥配置一致后再重试。",
                prefix),
        };
    }

    private string? TryGetConfiguredPrefix()
    {
        try
        {
            return _bindingProvider()?.TestRootPrefix;
        }
        catch
        {
            return null;
        }
    }

    private V4TestSyncSnapshot SetError(
        long expectedGen,
        string errorMessage,
        string nextActionHint,
        string? prefix,
        string? stageOverride = null) =>
        UpdateForGen(expectedGen, prev => prev with
        {
            Phase = V4TestSyncPhase.Error,
            IsRunning = false,
            StageText = stageOverride ?? errorMessage,
            ErrorMessage = errorMessage,
            NextActionHint = nextActionHint,
            TestRootPrefix = prefix ?? prev.TestRootPrefix,
        });

    private V4TestSyncSnapshot UpdateForGen(long expectedGen, Func<V4TestSyncSnapshot, V4TestSyncSnapshot> update)
    {
        if (Interlocked.Read(ref _bindingGeneration) != expectedGen)
        {
            return Snapshot;
        }

        return UpdateSnapshot(update);
    }

    private V4TestSyncSnapshot UpdateSnapshot(Func<V4TestSyncSnapshot, V4TestSyncSnapshot> update)
    {
        V4TestSyncSnapshot next;
        lock (_stateLock)
        {
            next = update(_snapshot);
            _snapshot = next;
        }

        SnapshotChanged?.Invoke(this, next);
        return next;
    }

    public void Dispose()
    {
        Cancel();
        _runGate.Dispose();
    }
}
