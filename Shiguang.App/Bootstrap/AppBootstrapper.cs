using FuX.Core.Aot.Localization;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Diagnostics;
using Shiguang.App.Navigation;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Navigation;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Shiguang.Infrastructure.Reader;
using Shiguang.Infrastructure.Platform;
using Shiguang.Infrastructure.Sync;
using Shiguang.Core.Sync;
using Shiguang.Core.VaultSync;
using Shiguang.Core.Accounting;
using Shiguang.Core.Reports;
using Shiguang.Core.Ai;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Updates;

namespace Shiguang.App.Bootstrap;

public static class AppBootstrapper
{
    /// <param name="startAiIpcServer">
    /// Explicit opt-in for the desktop AI-access IPC listener. The
    /// real desktop shell passes true; mobile heads and tests leave
    /// it false so nothing binds a pipe/socket. This must NOT be
    /// inferred from <paramref name="packageStorage"/> being null:
    /// App.axaml.cs always passes an explicit StorageOptions, so the
    /// old null-check meant the production desktop listener never
    /// started and the bridge reported APP_NOT_RUNNING while the app
    /// was running (device-found 2026-12-25).
    /// </param>
    public static ServiceProvider BuildServiceProvider(
        StorageOptions? packageStorage = null,
        bool startAiIpcServer = false)
    {
        var services = new ServiceCollection();

        // First registration. AddFuXLocalization initializes
        // LocalizationService.Instance immediately (default zh-CN, no
        // system-language detection) so every view created from this
        // provider can bind {localize:Loc}.
        // LocalApplicationData/Shiguang is writable on desktop, Android, and iOS.
        var storage = packageStorage ?? CreateStorageOptions();
        var dataDirectory = storage.DataDirectory;

        // Factory reset resume: a wipe that could not finish in the
        // previous process (locked files) left its marker behind.
        // Finish erasing before localization reads language.json or
        // anything opens the database, so this launch is a clean
        // first run.
        if (packageStorage is null && Services.FactoryResetService.WipePendingIfAny(dataDirectory))
        {
            CrashLog.Step("factory-reset: pending wipe completed at boot");
        }
        // Never sync-over-async here (2026-12-23 black screen): this
        // runs on the UI thread before the first frame; the async
        // read queued behind the migrator gate/DDL busy-wait and the
        // splash fell through to pure black. Lightweight sync read
        // with a short busy timeout, defaulting to zh on any failure.
        var packageLanguage = packageStorage is null ? LanguageType.zh :
            SqliteSettingsService.TryGetRawSync(storage, SettingKeys.UiLanguage) == "en"
                ? LanguageType.en : LanguageType.zh;
        services.AddFuXLocalization<App>(options =>
        {
            options.Source = "Shiguang.App.Localization.Resources";
            options.Dictionary = "AppTranslations";
            options.DefaultLanguage = packageLanguage;
            options.NeutralCultureName = "zh-CN";
            options.PersistLanguage = packageStorage is null;
            options.PreferencePath = Path.Combine(dataDirectory, "language.json");
        });

        services.AddSingleton(storage);
        // Phase 3 B2: the diary repository is registered as its
        // concrete type first — the encryption session reads its key
        // material through the repository's meta store, and the
        // repository encrypts through the session, so the link between
        // them is wired after the provider is built (see the end of
        // this method) instead of through constructor injection, which
        // would be circular.
        services.AddSingleton<SqliteDiaryRepository>();
        services.AddSingleton<IDiaryRepository>(provider => provider.GetRequiredService<SqliteDiaryRepository>());
        services.AddSingleton<IDiaryEncryptionMetaStore>(provider => provider.GetRequiredService<SqliteDiaryRepository>());
        // Remembered unlock (F1/F2): custody is a singleton (one
        // wrapped key, one state file per process) and the session
        // is its only consumer. Android registers the Keystore
        // implementation through the overrides; Windows desktop gets
        // the DPAPI implementation with its state + key files in the
        // (non-roaming) LocalApplicationData data directory, beside
        // the database but never inside it; Linux/iOS keep the
        // unsupported default; macOS uses Keychain and offer no switch (plan §2.4). The
        // session factory threads custody plus the real default-book
        // id provider for the AAD binding (review M5).
        if (PlatformServiceOverrides.DiaryKeyCustodyService is { } diaryKeyCustodyService)
        {
            services.AddSingleton<IDiaryKeyCustodyService>(diaryKeyCustodyService);
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IDiaryKeyCustodyService>(
                new WindowsDiaryKeyCustodyService(
                    Path.Combine(dataDirectory, WindowsDiaryKeyCustodyService.StateFileName),
                    Path.Combine(dataDirectory, WindowsDiaryKeyCustodyService.KeyFileName)));
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IDiaryKeyCustodyService>(
                new MacDiaryKeyCustodyService(
                    Path.Combine(dataDirectory, MacDiaryKeyCustodyService.StateFileName)));
        }
        else
        {
            services.AddSingleton<IDiaryKeyCustodyService, UnsupportedDiaryKeyCustodyService>();
        }

        // WebDAV sync B1 (plan M13): credential custody singleton,
        // same platform split as remembered unlock but a fully
        // independent alias/state file. The request gate is a
        // singleton so the budget spans probe + sync rounds.
        if (PlatformServiceOverrides.WebDavCredentialCustodyService is { } webDavCustodyService)
        {
            services.AddSingleton<IWebDavCredentialCustodyService>(webDavCustodyService);
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IWebDavCredentialCustodyService>(
                new WindowsWebDavCredentialCustodyService(
                    Path.Combine(dataDirectory, WindowsWebDavCredentialCustodyService.StateFileName)));
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IWebDavCredentialCustodyService>(
                new MacWebDavCredentialCustodyService(
                    Path.Combine(dataDirectory, MacWebDavCredentialCustodyService.StateFileName)));
        }
        else
        {
            services.AddSingleton<IWebDavCredentialCustodyService,
                UnsupportedWebDavCredentialCustodyService>();
        }

        // BYOK AI channel custody: same platform split, independent
        // alias/state file/domain. No secure storage = AI unavailable,
        // stated plainly; the API key is never stored in plaintext,
        // settings, sync or logs.
        if (PlatformServiceOverrides.AiCredentialCustodyService is { } aiCustodyService)
        {
            services.AddSingleton<IAiCredentialCustodyService>(aiCustodyService);
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IAiCredentialCustodyService>(
                new WindowsAiCredentialCustodyService(
                    Path.Combine(dataDirectory, WindowsAiCredentialCustodyService.StateFileName)));
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IAiCredentialCustodyService>(
                new MacAiCredentialCustodyService(
                    Path.Combine(dataDirectory, MacAiCredentialCustodyService.StateFileName)));
        }
        else
        {
            services.AddSingleton<IAiCredentialCustodyService,
                UnsupportedAiCredentialCustodyService>();
        }

        services.AddSingleton<IWebDavRequestGate>(_ => new WebDavRequestGate());
        // WebDAV sync B2: local raw store for the engine. The
        // engine itself is constructed by the B3 wizard once
        // credentials exist (client + gate + session + store);
        // trigger wiring (open/close/debounce/unlock-resume)
        // lands with the settings page.
        services.AddSingleton<SqliteSyncStore>();
        services.AddSingleton<ISyncLocalStore>(
            provider => provider.GetRequiredService<SqliteSyncStore>());
        // V4 content-sync local store (same business database
        // file, its own tables). V4 is the only diary sync
        // engine (2026-12-25 formal switch after real-device
        // dual-end verification).
        services.AddSingleton<ISyncV4LocalStore>(
            provider => new SqliteSyncV4Store(
                provider.GetRequiredService<StorageOptions>()));
        // WebDAV sync B3: the coordinator owns the engine
        // lifecycle + triggers; the settings/wizard view-model
        // is a singleton shared by both shells (never coexisting
        // in one process), like the book-management page.
        services.AddSingleton<Services.SyncCoordinator>(provider =>
            new Services.SyncCoordinator(
                provider.GetRequiredService<ISyncLocalStore>(),
                provider.GetRequiredService<IDiaryEncryptionSession>(),
                provider.GetRequiredService<IWebDavCredentialCustodyService>(),
                provider.GetRequiredService<IWebDavRequestGate>(),
                Path.Combine(dataDirectory, "no-backup"),
                (credentials, allowInsecureHttp) => new WebDavClientAdapter(
                    credentials, allowInsecureHttp,
                    provider.GetRequiredService<IWebDavRequestGate>()),
                provider.GetRequiredService<ISyncV4LocalStore>(),
                rebuildJob: provider.GetRequiredService<DiarySearchIndexRebuildJob>()));
        services.AddSingleton<SyncSettingsViewModel>();

        services.AddSingleton<IDiaryEncryptionSession>(provider => new DiaryEncryptionSession(
            provider.GetRequiredService<IDiaryEncryptionMetaStore>(),
            provider.GetRequiredService<IDiaryKeyCustodyService>(),
            async cancellationToken =>
                (await provider.GetRequiredService<IDiaryRepository>()
                    .GetDefaultBookAsync(cancellationToken).ConfigureAwait(false)).Id));
        // Phase 3 B5 (plan §三.1 / M16): the KDF calibration sink.
        // Every unlock that runs an Argon2id derivation reports its
        // wall time here; the sink records the sample and writes one
        // `diary-unlock:` line per unlock into startup.log, which on
        // Android is retrievable from Downloads/ShiguangLogs (see
        // EarlyLog.CopyPreviousLogsToDownloads). The median verdict
        // needs n ≥ 5 cold-start samples from the device — the
        // in-process median only covers warm re-unlocks, so the
        // acceptance procedure reads the per-launch lines, not this
        // process's median. VM timings are never calibration evidence.
        services.AddSingleton<UnlockDurationStatistics>();
        // Phase 3 B3: the bulk job (single instance, both directions),
        // the save ↔ lock gate, and the password-flow orchestration.
        services.AddSingleton<IDiaryBulkEncryptionStore>(provider => provider.GetRequiredService<SqliteDiaryRepository>());
        services.AddSingleton<DiaryBulkEncryptionJob>();
        services.AddSingleton<IDiarySearchIndexStore>(provider => provider.GetRequiredService<SqliteDiaryRepository>());
        services.AddSingleton<DiarySearchIndexRebuildJob>();
        services.AddSingleton<IDiaryLockCoordinator, DiaryLockCoordinator>();
        services.AddSingleton<IDiaryEncryptionService, DiaryEncryptionService>();
        services.AddSingleton<IDiaryCategoryRepository, SqliteDiaryCategoryRepository>();
        // Directories + AI access (phase 1+2): directories sync like
        // categories; grants/tokens/audit are local-only. The action
        // service is the single permission gate for the MCP bridge;
        // locked diary refuses every tool. The directory repository
        // shares the app diary repository so entry bodies decrypt
        // through the same encryption session.
        services.AddSingleton<IDirectoryRepository>(provider =>
            new SqliteDirectoryRepository(
                storage, provider.GetRequiredService<IDiaryRepository>()));
        services.AddSingleton<IAiAccessStore>(_ => new SqliteAiAccessStore(storage));
        services.AddSingleton<AiActionService>(provider => new AiActionService(
            provider.GetRequiredService<IDirectoryRepository>(),
            provider.GetRequiredService<IDiaryRepository>(),
            provider.GetRequiredService<IAiAccessStore>(),
            () => provider.GetRequiredService<IDiaryEncryptionSession>().IsUnlocked,
            provider.GetRequiredService<IDiaryTagRepository>()));
        services.AddSingleton<AiToolDispatcher>();
        services.AddSingleton<Services.AiIpcServer>(provider =>
            new Services.AiIpcServer(
                provider.GetRequiredService<AiToolDispatcher>(), dataDirectory));
        services.AddSingleton<BuiltinDirectoryTools>(provider =>
            new BuiltinDirectoryTools(
                provider.GetRequiredService<AiActionService>(),
                provider.GetRequiredService<IAiAccessStore>(),
                provider.GetRequiredService<IDiaryRepository>()));
        services.AddTransient<DirectoriesViewModel>(provider =>
            new DirectoriesViewModel(
                provider.GetRequiredService<IDirectoryRepository>(),
                provider.GetRequiredService<IAiAccessStore>(),
                dataDirectory,
                provider.GetService<ISecureClipboardService>(),
                aiCustody: provider.GetService<IAiCredentialCustodyService>()));
        services.AddSingleton<IDiaryTagRepository, SqliteDiaryTagRepository>();
        services.AddSingleton<IAttachmentRepository, SqliteAttachmentRepository>();
        services.AddSingleton<IAttachmentStorageService, AttachmentStorageService>();
        services.AddSingleton<IDiarySearchService, SqliteDiarySearchService>();
        services.AddSingleton<IDiaryArchiveService, SqliteDiaryArchiveService>();
        services.AddSingleton<IDiaryCalendarService, DiaryCalendarService>();
        services.AddSingleton<IDiaryStatisticsService, DiaryStatisticsService>();
        services.AddSingleton<IDiaryTimelineService, DiaryTimelineService>();
        services.AddSingleton<IEditorDocumentService>(provider =>
            new EditorDocumentService(
                storage, provider.GetRequiredService<IDiaryEncryptionSession>())
            {
                DiagnosticSink = line => CrashLog.Step(line)
            });
        // Attachment encryption stage 1: background migration of
        // existing plaintext attachments after unlock (resolved
        // eagerly below so its unlock subscription is live).
        services.AddSingleton<AttachmentEncryptionMigrationJob>(provider =>
            new AttachmentEncryptionMigrationJob(
                storage, provider.GetRequiredService<IDiaryEncryptionSession>())
            {
                DiagnosticSink = line => CrashLog.Step(line)
            });
        services.AddSingleton<IMarkdownRenderService, MarkdownRenderService>();
        services.AddSingleton<ITemplateService, SqliteTemplateService>();
        // Local-only entry history snapshots (schema v17).
        services.AddSingleton<SqliteEntrySnapshotRepository>();
        services.AddSingleton<IEntrySnapshotRepository>(
            provider => provider.GetRequiredService<SqliteEntrySnapshotRepository>());
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<ISettingsService, SqliteSettingsService>();
        // Factory reset: erases the whole data directory plus platform
        // custody (remembered unlock / WebDAV credentials).
        services.AddSingleton<Services.IFactoryResetService>(provider =>
            new Services.FactoryResetService(
                storage,
                provider.GetRequiredService<IDiaryKeyCustodyService>(),
                provider.GetRequiredService<IWebDavCredentialCustodyService>(),
                provider.GetService<INotificationService>(),
                provider.GetRequiredService<IAiCredentialCustodyService>()));

        // Password vault: the repository only stores ciphertext; the
        // session is the single owner of the in-memory vault key.
        services.AddSingleton<IPasswordVaultRepository, SqlitePasswordVaultRepository>();
        services.AddSingleton<IVaultSession, VaultSession>();

        // Vault WebDAV sync P1: snapshot-shard engine sharing the
        // diary-sync credential custody + request gate; independent
        // opt-in, unlocked-session-only triggers.
        services.AddSingleton<IVaultSyncLocalStore, SqliteVaultSyncStore>();
        services.AddSingleton<Services.VaultSyncCoordinator>(provider =>
            new Services.VaultSyncCoordinator(
                provider.GetRequiredService<IVaultSyncLocalStore>(),
                provider.GetRequiredService<IPasswordVaultRepository>(),
                provider.GetRequiredService<IVaultSession>(),
                provider.GetRequiredService<IWebDavCredentialCustodyService>(),
                provider.GetRequiredService<ISyncLocalStore>(),
                (credentials, allowInsecureHttp) => new WebDavClientAdapter(
                    credentials, allowInsecureHttp,
                    provider.GetRequiredService<IWebDavRequestGate>())));

        // Accounting MVP: envelope store + service (HKDF from the
        // Diary Key via the session) + independent-opt-in WebDAV
        // sync reusing the diary-sync custody/gate/configuration.
        services.AddSingleton<IAccountingStore, SqliteAccountingStore>();
        services.AddSingleton<AccountingService>(provider => new AccountingService(
            provider.GetRequiredService<IAccountingStore>(),
            provider.GetRequiredService<IDiaryEncryptionSession>()));
        services.AddSingleton<IAccountingAnalyticsService, AccountingAnalyticsService>();
        services.AddSingleton<Services.AccountingSyncCoordinator>(provider =>
            new Services.AccountingSyncCoordinator(
                provider.GetRequiredService<AccountingService>(),
                provider.GetRequiredService<IWebDavCredentialCustodyService>(),
                async cancellationToken =>
                    await provider.GetRequiredService<ISyncLocalStore>().GetMetaAsync(
                        SyncMetaKeys.InsecureHttpAcknowledged, cancellationToken)
                        .ConfigureAwait(false) == "1",
                (credentials, allowInsecureHttp) => new WebDavClientAdapter(
                    credentials, allowInsecureHttp,
                    provider.GetRequiredService<IWebDavRequestGate>())));
        // Unified single-entry sync: one master switch over the
        // three lines, managed only from the sync center.
        services.AddSingleton<Services.UnifiedSyncCoordinator>(provider =>
            new Services.UnifiedSyncCoordinator(
                provider.GetRequiredService<ISyncLocalStore>(),
                provider.GetRequiredService<Services.SyncCoordinator>(),
                provider.GetRequiredService<Services.AccountingSyncCoordinator>(),
                provider.GetRequiredService<Services.VaultSyncCoordinator>()));
        // P0 local year/month report: pure on-device aggregation
        // over the diary repository + accounting analytics kernel.
        services.AddSingleton<ILocalReportService, LocalReportService>();
        services.AddTransient<LocalReportViewModel>(provider => new LocalReportViewModel(
            provider.GetRequiredService<IDiaryRepository>(),
            provider.GetRequiredService<AccountingService>(),
            reports: provider.GetRequiredService<ILocalReportService>()));
        // AI Q&A + organize (BYOK): audit log is a local file beside
        // the database (tier/tools/counts/host only, never content).
        services.AddSingleton<IAiAuditLog>(_ =>
            new FileAiAuditLog(Path.Combine(dataDirectory, "ai-audit.log")));
        services.AddTransient<AiChatViewModel>(provider => new AiChatViewModel(
            provider.GetRequiredService<IAiCredentialCustodyService>(),
            provider.GetRequiredService<ISettingsService>(),
            provider.GetRequiredService<IDiaryRepository>(),
            provider.GetRequiredService<IDiaryTagRepository>(),
            provider.GetRequiredService<IDiaryCategoryRepository>(),
            provider.GetRequiredService<IDiarySearchService>(),
            provider.GetRequiredService<AccountingService>(),
            provider.GetRequiredService<IAiAuditLog>(),
            directoryTools: provider.GetRequiredService<BuiltinDirectoryTools>()));
        services.AddTransient<AccountingViewModel>(provider => new AccountingViewModel(
            provider.GetRequiredService<AccountingService>(),
            sync: provider.GetRequiredService<Services.AccountingSyncCoordinator>(),
            unifiedSync: provider.GetRequiredService<Services.UnifiedSyncCoordinator>(),
            export: provider.GetRequiredService<IExportFileService>(),
            analytics: provider.GetRequiredService<IAccountingAnalyticsService>()));

        // SSH host-key trust (TOFU): plaintext public key material, kept
        // independent of the vault so trust checks work while locked.
        services.AddSingleton<ISshKnownHostsRepository, SqliteSshKnownHostsRepository>();

        // SSH session layer (B3): the connector owns SSH.NET and the
        // auth fallback chain; the connection service owns the
        // credential path out of the vault and the TOFU policy.
        services.AddSingleton<ISshConnector, SshConnector>();
        services.AddSingleton<ISshConnectionService, SshConnectionService>();

        // Novel reader (B1): metadata repository + the file-owning
        // library service (per-book directories under the data folder).
        services.AddSingleton<IReaderRepository, SqliteReaderRepository>();
        services.AddSingleton<IReaderLibraryService, ReaderLibraryService>();

        // The file picker is backed by Avalonia's StorageProvider; the host
        // view registers its TopLevel with the service once attached.
        services.AddSingleton<IFilePickerService, StorageProviderFilePickerService>();

        // Attachment open + photo capture (Phase 2 package C): Android
        // registers its FileProvider opener and TakePicture capture
        // through the overrides; elsewhere the file opener falls back
        // to the shared TopLevel launcher and capture is honestly
        // unavailable (the photo entry hides itself).
        if (PlatformServiceOverrides.FileOpenService is { } fileOpenService)
        {
            services.AddSingleton<IFileOpenService>(fileOpenService);
        }
        else
        {
            services.AddSingleton<IFileOpenService, TopLevelFileOpenService>();
        }

        if (PlatformServiceOverrides.CameraCaptureService is { } cameraCaptureService)
        {
            services.AddSingleton<ICameraCaptureService>(cameraCaptureService);
        }
        else
        {
            services.AddSingleton<ICameraCaptureService, UnsupportedCameraCaptureService>();
        }

        // Retention reminders: Android registers its framework
        // NotificationManager/AlarmManager implementation through the
        // overrides; every other platform gets the honest unsupported
        // default, which hides the reminder settings and makes
        // scheduling a no-op.
        if (PlatformServiceOverrides.NotificationService is { } notificationService)
        {
            services.AddSingleton<INotificationService>(notificationService);
        }
        else
        {
            services.AddSingleton<INotificationService, NoopNotificationService>();
        }

        services.AddSingleton<IPlatformInfoService, DefaultPlatformInfoService>();

        // About page: the display version comes from the platform's own
        // version record — Android registers its package-info
        // implementation through the overrides before the app is built;
        // everywhere else the app assembly's informational version (from
        // the single <Version> in Directory.Build.props) is the source.
        // External links (browser / mail composer) go through the shell
        // TopLevel's launcher, registered by the shells like the
        // clipboard service.
        if (PlatformServiceOverrides.AppVersionService is { } appVersionService)
        {
            services.AddSingleton<IAppVersionService>(appVersionService);
        }
        else
        {
            services.AddSingleton<IAppVersionService>(
                new AssemblyAppVersionService(typeof(App).Assembly));
        }

        services.AddSingleton<IExternalLinkService, TopLevelExternalLinkService>();

        // Daily update check (anonymous aggregate counting server-side;
        // switch on the About page). Registered here, triggered once
        // from App startup — never from provider construction, so
        // tests building a provider make no request.
        services.AddSingleton<IUpdateCheckService, UpdateCheckService>();

        // Novel reader B2 platform seams (brightness / keep-screen-on /
        // immersion, design §6.4): Android registers real
        // implementations through PlatformServiceOverrides before the
        // app is built; the shared defaults are the honest desktop
        // states (brightness: permanently follow-system, slider
        // greyed; keep-screen-on: OS policy; immersion: the App-layer
        // window-fullscreen implementation).
        if (PlatformServiceOverrides.WindowBrightnessService is { } brightnessService)
        {
            services.AddSingleton<IWindowBrightnessService>(brightnessService);
        }
        else
        {
            services.AddSingleton<IWindowBrightnessService, NoopWindowBrightnessService>();
        }

        if (PlatformServiceOverrides.KeepScreenOnService is { } keepScreenOnService)
        {
            services.AddSingleton<IKeepScreenOnService>(keepScreenOnService);
        }
        else
        {
            services.AddSingleton<IKeepScreenOnService, NoopKeepScreenOnService>();
        }

        if (PlatformServiceOverrides.ImmersiveModeService is { } immersiveModeService)
        {
            services.AddSingleton<IImmersiveModeService>(immersiveModeService);
        }
        else
        {
            services.AddSingleton<IImmersiveModeService, DesktopImmersiveModeService>();
        }

        // Biometric app-lock unlock: Android registers its framework
        // BiometricPrompt implementation through the overrides; every
        // other platform gets the honest unsupported default, which
        // keeps the settings row hidden and the lock flow PIN-only.
        if (PlatformServiceOverrides.BiometricUnlockService is { } biometricUnlockService)
        {
            services.AddSingleton<IBiometricUnlockService>(biometricUnlockService);
        }
        else
        {
            services.AddSingleton<IBiometricUnlockService, UnsupportedBiometricUnlockService>();
        }

        // Share / export: a platform head may have registered real
        // implementations through PlatformServiceOverrides before the app
        // was created (Android: system share sheet + MediaStore exports);
        // otherwise the shared defaults apply (share unavailable, exports
        // into the app data directory).
        var shareIsDefault = PlatformServiceOverrides.ShareService is null;
        var exportIsDefault = PlatformServiceOverrides.ExportFileService is null;
        if (PlatformServiceOverrides.ShareService is { } shareService)
        {
            services.AddSingleton<IShareService>(shareService);
        }
        else
        {
            services.AddSingleton<IShareService, NoopShareService>();
        }

        var exportFileService = PlatformServiceOverrides.ExportFileService ?? new LocalExportFileService();
        services.AddSingleton<IExportFileService>(provider => storage.IsPackage
            ? new Services.AttachmentExportFileService(exportFileService,
                provider.GetRequiredService<IAttachmentRepository>(),
                provider.GetRequiredService<IAttachmentStorageService>())
            : exportFileService);

        // Soft keyboard: same override pattern. Unlike share/export this
        // one is deliberately NOT part of the user-facing capability
        // warnings below — its no-op fallback is benign (worst case is
        // the pre-fix behavior, a keyboard that stays up over a page),
        // and iOS has no implementation yet, so warning on every mobile
        // platform would be a false alarm there. On Android, where the
        // head does register an implementation, a missing override is
        // still worth one diagnosable line in the startup log.
        var softKeyboardIsDefault = PlatformServiceOverrides.SoftKeyboardService is null;
        if (PlatformServiceOverrides.SoftKeyboardService is { } softKeyboardService)
        {
            services.AddSingleton<ISoftKeyboardService>(softKeyboardService);
        }
        else
        {
            services.AddSingleton<ISoftKeyboardService, NoopSoftKeyboardService>();
        }

        if (softKeyboardIsDefault && OperatingSystem.IsAndroid())
        {
            CrashLog.Step("WARNING soft keyboard service fell back to the no-op default on Android");
        }

        // Vault clipboard: same override pattern (Android registers a
        // native implementation that can mark clips as sensitive at the
        // OS level). The shared TopLevel default still enforces the
        // 30-second compare-and-clear, so a missing override degrades
        // only the OS-level sensitive flag — no capability warning.
        if (PlatformServiceOverrides.ClipboardService is { } clipboardService)
        {
            services.AddSingleton<ISecureClipboardService>(clipboardService);
        }
        else
        {
            services.AddSingleton<ISecureClipboardService, TopLevelSecureClipboardService>();
        }

        // Screen protection (FLAG_SECURE on Android) for the vault
        // overlay; the shared default is a deliberate no-op off-Android.
        if (PlatformServiceOverrides.ScreenProtectionService is { } screenProtectionService)
        {
            services.AddSingleton<IScreenProtectionService>(screenProtectionService);
        }
        else
        {
            services.AddSingleton<IScreenProtectionService, NoopScreenProtectionService>();
        }

        // Never degrade silently on mobile (review item #2): if a
        // single-view platform ends up with the shared defaults, the
        // platform head forgot (or was too late) to register its
        // implementations. Record the degradation so the shell can show
        // it, and leave a line in the startup log.
        var capabilityWarnings = PlatformCapabilityChecker.Evaluate(
            isMobilePlatform: OperatingSystem.IsAndroid() || OperatingSystem.IsIOS(),
            shareIsDefaultImplementation: shareIsDefault,
            exportIsDefaultImplementation: exportIsDefault);
        services.AddSingleton(new PlatformCapabilityStatus(capabilityWarnings));
        services.AddSingleton<Theming.AppThemeService>();
        foreach (var warning in capabilityWarnings)
        {
            CrashLog.Step($"WARNING platform capability degraded: {warning}");
        }

        // Panel and editor view-models are shell-scoped state holders:
        // exactly one shell is resolved per app run (desktop or mobile,
        // never both), and scoped-from-root gives every consumer in that
        // shell's graph the same instance — the sharing the shells have
        // always relied on (e.g. the entry info page must act on the very
        // DiaryEditorViewModel the editor view is bound to). Registering
        // them scoped makes that sharing explicit instead of depending on
        // manual construction inside the shells (review items #1/#5).
        // MobileCardActionsViewModel / MobileEditorSessionViewModel are
        // scoped for the same reason, concretely: the card long-press
        // suppression is ARMED on the shell's CardActions (the view's
        // timer tick) and CONSUMED by the editor session's open path
        // through its own injected CardActions. Registered transient,
        // the container built one instance for each consumer, the flag
        // was set on one and read from the other, and the suppression
        // never once fired on device — while every hand-constructed
        // test fixture passed a single shared instance and stayed
        // green (device defect, long-press release recurrence;
        // pinned by ProductionShellSuppressionTests).
        services.AddScoped<DiaryListViewModel>();
        services.AddScoped<DiaryEditorViewModel>();
        services.AddScoped<CalendarPanelViewModel>();
        services.AddScoped<TagPanelViewModel>();
        services.AddScoped<ArchivePanelViewModel>();
        services.AddScoped<CategoryPanelViewModel>();
        services.AddScoped<TimelinePanelViewModel>();
        services.AddScoped<StatisticsPanelViewModel>();
        services.AddScoped<EditorStatusViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<AppLockViewModel>();
        services.AddTransient<ReminderSettingsViewModel>();
        services.AddTransient<MobileEntryInfoViewModel>();
        services.AddTransient<MobileDiaryViewModel>();
        services.AddTransient<MobileFavoritesViewModel>();
        services.AddTransient<MobileSearchViewModel>();
        services.AddScoped<MobileCardActionsViewModel>();
        services.AddTransient<MobileExcerptDetailViewModel>();
        services.AddScoped<MobileEditorSessionViewModel>();
        // Phase 3 B4: the encryption page is a singleton — the
        // desktop shell and the mobile shell host the SAME
        // view-model (never simultaneously in one process), so the
        // page state (Setup / Unlock / Status) cannot drift between
        // the two shells' entry points. Since C1 it is the diary-book
        // management page; the first-use wizard is a singleton for the
        // same reason (one first-use verdict per process).
        services.AddSingleton<DiaryEncryptionViewModel>();
        // C2 whole-book login presentation: singleton like the
        // management page (one login round per process; the two
        // shells never coexist), separate page state (R3.4).
        services.AddSingleton<BookLoginViewModel>();
        services.AddSingleton<BookSetupWizardViewModel>();
        services.AddTransient<VaultViewModel>();
        services.AddTransient<SshServersViewModel>();
        services.AddTransient<SshTerminalViewModel>();
        services.AddTransient<MobileProfileViewModel>();
        services.AddTransient<MobileRecycleBinViewModel>();
        services.AddTransient<AboutViewModel>();
        services.AddTransient<ReaderShelfViewModel>();
        // Novel reader B2: the reading session is SCOPED (not
        // transient) so the mobile shell, the desktop shell and the
        // app-level backgrounding hook all share one session per
        // provider scope — one open book, one progress writer.
        services.AddScoped<ReaderSessionViewModel>();
        services.AddTransient<MainViewModel>();
        services.AddTransient<MobileMainViewModel>();

        var provider = services.BuildServiceProvider();

        // Phase 3 B2 wiring (see the registration comment above):
        // the repository encrypts through the session, the session
        // reads its key material through the repository.
        provider.GetRequiredService<SqliteDiaryRepository>().EncryptionSession =
            provider.GetRequiredService<IDiaryEncryptionSession>();
        // Attachment encryption: sync reads/writes SGATT
        // ciphertext under random object ids (stage 2), verified
        // through the session; the migration job starts listening
        // for unlock.
        provider.GetRequiredService<SqliteSyncStore>().EncryptionSession =
            provider.GetRequiredService<IDiaryEncryptionSession>();
        _ = provider.GetRequiredService<AttachmentEncryptionMigrationJob>();
        // Phase 3 B4 wiring: the lock-time FTS clearing waits for the
        // rebuild job to pause, so the repository needs the job the
        // same post-construction way it needs the session.
        provider.GetRequiredService<SqliteDiaryRepository>().SearchIndexRebuildJob =
            provider.GetRequiredService<DiarySearchIndexRebuildJob>();
        // Phase 3 B3 wiring: content saves register with the save ↔
        // lock gate, so a lock request can wait them out instead of
        // racing them.
        provider.GetRequiredService<SqliteDiaryRepository>().LockCoordinator =
            provider.GetRequiredService<IDiaryLockCoordinator>();
        // Snapshot payloads seal under the same Diary Key.
        provider.GetRequiredService<SqliteEntrySnapshotRepository>().EncryptionSession =
            provider.GetRequiredService<IDiaryEncryptionSession>();
        // Phase 3 B5 wiring: plug the KDF calibration sink into the
        // session (registered above). One `diary-unlock:` line per
        // derivation, flushed to startup.log immediately — a kill
        // right after unlock still leaves the sample behind.
        // Review H5: custody + self-heal diagnostics into the same
        // retrievable startup log (result codes / exception type
        // names / levels / clear reasons only, review H6).
        provider.GetRequiredService<IDiaryKeyCustodyService>().DiagnosticSink =
            line => CrashLog.Step(line);
        provider.GetRequiredService<IDiaryEncryptionSession>().RememberedDiagnosticSink =
            line => CrashLog.Step(line);
        var unlockStatistics = provider.GetRequiredService<UnlockDurationStatistics>();
        provider.GetRequiredService<IDiaryEncryptionSession>().UnlockTimingSink = elapsed =>
        {
            unlockStatistics.AddSample(elapsed);
            var median = unlockStatistics.Median;
            CrashLog.Step(
                $"diary-unlock: argon2id={elapsed.TotalMilliseconds:F0}ms "
                + $"samples={unlockStatistics.SampleCount} "
                + $"median={(median is { } value ? $"{value.TotalMilliseconds:F0}ms" : "n/a (<5 samples)")}");

        };

        // Desktop AI-access IPC: the bridge connects here. Started
        // only when the caller explicitly opts in (the desktop shell
        // in App.axaml.cs) and never on mobile — phase 2 pairing is
        // desktop-only, and tests must not bind sockets unless they
        // ask. Even with the master switch off the listener answers,
        // so the bridge relays AI_ACCESS_DISABLED instead of a
        // misleading "app not running". A second provider for the
        // same data directory (package switch) displaces the first
        // listener via AiIpcServer's endpoint stack; disposing the
        // newcomer restores the previous one.
        if (startAiIpcServer
            && !OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS())
        {
            try
            {
                provider.GetRequiredService<Services.AiIpcServer>().Start();
            }
            catch (Exception ex)
            {
                CrashLog.Step($"ai-ipc: start failed {ex.GetType().Name}");
            }
        }

        return provider;
    }

    private static StorageOptions CreateStorageOptions() => StorageOptions.CreateDefault();
}
