using FuX.Core.Aot.Localization;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Diagnostics;
using Shiguang.App.Navigation;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.Navigation;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Shiguang.Infrastructure.Reader;
using Shiguang.Infrastructure.Platform;

namespace Shiguang.App.Bootstrap;

public static class AppBootstrapper
{
    public static ServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();

        // First registration. AddFuXLocalization initializes
        // LocalizationService.Instance immediately (default zh-CN, no
        // system-language detection) so every view created from this
        // provider can bind {localize:Loc}. The preference file is
        // language.json beside the database. FuXLocalizationOptions.PreferencePath
        // is set from Lumora; the copied FUXGen2 sources are not modified.
        // LocalApplicationData/Shiguang is writable on desktop, Android, and iOS.
        var storage = CreateStorageOptions();
        var dataDirectory = Path.GetDirectoryName(storage.DatabasePath)
            ?? throw new InvalidOperationException("The Shiguang data directory could not be resolved.");
        services.AddFuXLocalization<App>(options =>
        {
            options.Source = "Shiguang.App.Localization.Resources";
            options.Dictionary = "AppTranslations";
            options.DefaultLanguage = LanguageType.zh;
            options.NeutralCultureName = "zh-CN";
            options.PreferencePath = Path.Combine(dataDirectory, "language.json");
        });

        services.AddSingleton(storage);
        services.AddSingleton<IDiaryRepository, SqliteDiaryRepository>();
        services.AddSingleton<IDiaryCategoryRepository, SqliteDiaryCategoryRepository>();
        services.AddSingleton<IDiaryTagRepository, SqliteDiaryTagRepository>();
        services.AddSingleton<IAttachmentRepository, SqliteAttachmentRepository>();
        services.AddSingleton<IAttachmentStorageService, AttachmentStorageService>();
        services.AddSingleton<IDiarySearchService, SqliteDiarySearchService>();
        services.AddSingleton<IDiaryArchiveService, SqliteDiaryArchiveService>();
        services.AddSingleton<IDiaryCalendarService, DiaryCalendarService>();
        services.AddSingleton<IDiaryStatisticsService, DiaryStatisticsService>();
        services.AddSingleton<IDiaryTimelineService, DiaryTimelineService>();
        services.AddSingleton<IEditorDocumentService, EditorDocumentService>();
        services.AddSingleton<IMarkdownRenderService, MarkdownRenderService>();
        services.AddSingleton<ITemplateService, SqliteTemplateService>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<ISettingsService, SqliteSettingsService>();

        // Password vault: the repository only stores ciphertext; the
        // session is the single owner of the in-memory vault key.
        services.AddSingleton<IPasswordVaultRepository, SqlitePasswordVaultRepository>();
        services.AddSingleton<IVaultSession, VaultSession>();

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

        if (PlatformServiceOverrides.ExportFileService is { } exportFileService)
        {
            services.AddSingleton<IExportFileService>(exportFileService);
        }
        else
        {
            services.AddSingleton<IExportFileService, LocalExportFileService>();
        }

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

        return services.BuildServiceProvider();
    }

    private static StorageOptions CreateStorageOptions() => StorageOptions.CreateDefault();
}
