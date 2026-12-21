using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Services;
using Shiguang.Core.Updates;
using Shiguang.App.Diagnostics;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;

namespace Shiguang.App;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private MobileMainViewModel? _mobileViewModel;

    public override void Initialize()
    {
        // Diagnostics first: register global exception capture and open the
        // startup trail before anything else in the app can fail.
        CrashLog.Initialize();
        CrashLog.Step("App.Initialize begin");

        try
        {
            AvaloniaXamlLoader.Load(this);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("App.Initialize / AvaloniaXamlLoader.Load", ex);
            throw;
        }

        CrashLog.Step("App.Initialize completed (application XAML loaded)");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        CrashLog.Step("OnFrameworkInitializationCompleted begin");
        try
        {
            // Avalonia 12: data-annotations validation is off by default and binding
            // plugins are no longer configurable, so the old
            // DisableAvaloniaDataAnnotationValidation() removal is unnecessary.
            CrashLog.Step("bootstrap begin");
            _serviceProvider = AppBootstrapper.BuildServiceProvider();
            CrashLog.Step("service provider built");

            // Global theme (Phase 2 package F): load the persisted
            // choice and apply it before the first window appears.
            // Fire-and-forget: a settings read failure leaves the
            // XAML-declared Dark default in place.
            // Daily update check: fire-and-forget, at most once per
            // local day, silent on failure; a newer release only
            // surfaces on the About page. Off switch = zero requests.
            var updateCheck = _serviceProvider.GetService<IUpdateCheckService>();
            if (updateCheck is not null)
            {
                _ = updateCheck.CheckAsync();
            }

            var themeService = _serviceProvider.GetService<Theming.AppThemeService>();
            if (themeService is not null)
            {
                _ = themeService.InitializeAsync();
                CrashLog.Step("theme service initializing");
            }

            // Phase 3 B2: load diary key-material existence so the
            // repository knows from the first use whether encryption
            // is set up. Fire-and-forget: a failure leaves
            // HasEncryption false (locked-safe reads) and the
            // repository re-initializes the session on first use.
            // (The auto-lock background hooks stay unwired until B3:
            // locking mid-edit needs the R9 IsDirty-deferral UI.)
            var diarySession = _serviceProvider.GetService<IDiaryEncryptionSession>();
            if (diarySession is not null)
            {
                _ = diarySession.InitializeAsync();
                CrashLog.Step("diary encryption session initializing");
            }

            // Phase 3 B3: wire the diary session's background hooks
            // (reserved by B2, now connected). Backgrounding starts
            // the diary's background clock; returning after the grace
            // period locks through the save ↔ lock coordinator, so an
            // in-flight save finishes first and a dirty editor defers
            // the lock with its notice instead of losing the edit.
            // A 30-second idle tick covers the idle timeout the same
            // way on every lifetime (desktop has no background events).
            if (ApplicationLifetime is IActivatableLifetime activatableLifetime)
            {
                var vaultSession = _serviceProvider.GetRequiredService<IVaultSession>();
                var diaryLockCoordinator = _serviceProvider.GetService<IDiaryLockCoordinator>();
                // Avalonia reports backgrounding through Deactivated
                // (Kind == Background); every Activated event means the
                // app is back in the foreground.
                activatableLifetime.Deactivated += (_, e) =>
                {
                    if (e.Kind == ActivationKind.Background)
                    {
                        vaultSession.NotifyBackgrounded(DateTimeOffset.UtcNow);
                        diarySession?.NotifyBackgrounded(DateTimeOffset.UtcNow);
                        // C2 R2.3: backgrounding cancels any pending
                        // book-unlock intent on the live mobile shell.
                        _mobileViewModel?.NotifyBackgrounded();
                        // Reader B2: backgrounding is an immediate
                        // progress-write trigger (design §5.1). The
                        // session is scoped, so this resolves the same
                        // instance the shells read with.
                        var readerSession = _serviceProvider.GetService<ViewModels.ReaderSessionViewModel>();
                        if (readerSession is { IsBookOpen: true })
                        {
                            _ = readerSession.NotifyBackgroundedAsync();
                        }
                    }
                };
                activatableLifetime.Activated += (_, _) =>
                {
                    // Back in the foreground: pull whatever the
                    // other device uploaded meanwhile (throttled
                    // inside the coordinator; no polling).
                    var syncCoordinator = _serviceProvider
                        .GetService<Services.SyncCoordinator>();
                    if (syncCoordinator is not null)
                    {
                        _ = syncCoordinator.NotifyForegroundAsync();
                    }

                    vaultSession.CheckForegrounded(DateTimeOffset.UtcNow);
                    if (diarySession is { IsUnlocked: true }
                        && diaryLockCoordinator is not null
                        && diarySession.IsAutoLockDue(DateTimeOffset.UtcNow))
                    {
                        _ = diaryLockCoordinator.RequestLockAsync(diarySession, DiaryLockReason.Auto);
                    }
                };
            }

            StartDiaryIdleLockTimer();

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
                CrashLog.Step("MainViewModel resolved");
                desktop.MainWindow = new MainWindow
                {
                    DataContext = mainViewModel
                };
                WireDesktopCloseSync(desktop.MainWindow);
                CrashLog.Step("desktop MainWindow created");
            }
            else if (ApplicationLifetime is IActivityApplicationLifetime activityLifetime)
            {
                // Single-view platforms get the mobile shell (bottom tab bar,
                // card streams, full-screen editor page) instead of the
                // desktop three-pane layout. The factory runs after this
                // method returns, so view construction needs its own guard —
                // see CreateMobileMainView.
                var mobileViewModel = _serviceProvider.GetRequiredService<MobileMainViewModel>();
                _mobileViewModel = mobileViewModel;
                CrashLog.Step("MobileMainViewModel resolved");
                activityLifetime.MainViewFactory = () => CreateMobileMainView(mobileViewModel);
                CrashLog.Step("activity MainViewFactory registered");
            }
            else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
            {
                var mobileViewModel = _serviceProvider.GetRequiredService<MobileMainViewModel>();
                _mobileViewModel = mobileViewModel;
                CrashLog.Step("MobileMainViewModel resolved");
                singleViewPlatform.MainView = CreateMobileMainView(mobileViewModel);
                CrashLog.Step("single-view MobileMainView assigned");
            }
            else
            {
                CrashLog.Step(
                    $"WARNING: unrecognized application lifetime: {ApplicationLifetime?.GetType().FullName ?? "null"}");
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("OnFrameworkInitializationCompleted", ex);
            CrashLog.Step("startup failed; showing crash fallback view");
            ShowFallback(ex);
        }

        base.OnFrameworkInitializationCompleted();
        CrashLog.Step("OnFrameworkInitializationCompleted end");
    }

    /// <summary>
    /// Creates the mobile shell view, converting any construction failure
    /// (XAML, WebView adapter, …) into the crash fallback surface instead of
    /// a dead process.
    /// </summary>
    private static Control CreateMobileMainView(MobileMainViewModel mobileViewModel)
    {
        try
        {
            CrashLog.Step("MobileMainView creating");
            var view = new MobileMainView
            {
                DataContext = mobileViewModel
            };
            CrashLog.Step("MobileMainView created");
            return view;
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainView creation", ex);
            CrashLog.Step("MobileMainView creation failed; showing crash fallback view");
            return new CrashView(BuildCrashMessage(ex));
        }
    }

    /// <summary>
    /// Desktop app-close sync trigger (plan M12/M14, B4 wiring;
    /// mobile already fires it on backgrounding): the first
    /// close is cancelled while an enabled, unlocked session
    /// flushes pending changes, capped at 20 s so closing never
    /// hangs — checkpointed pushes keep partial progress, and
    /// anything left stays dirty for the next open. Locked or
    /// disabled sessions close immediately (M14: no sync
    /// network while locked).
    /// </summary>
    private void WireDesktopCloseSync(Window mainWindow)
    {
        // Returning to the desktop window pulls whatever the
        // phone uploaded while it sat in the background
        // (throttled inside the coordinator; the startup
        // activation is a no-op until sync is initialized,
        // and the app-open round covers that case).
        mainWindow.Activated += (_, _) =>
        {
            var coordinator = _serviceProvider
                ?.GetService<Services.SyncCoordinator>();
            if (coordinator is not null)
            {
                _ = coordinator.NotifyForegroundAsync();
            }
        };

        var closeSyncDone = false;
        mainWindow.Closing += (_, e) =>
        {
            if (closeSyncDone)
            {
                return;
            }

            var coordinator = _serviceProvider
                ?.GetService<Services.SyncCoordinator>();
            if (coordinator is not { IsEnabled: true })
            {
                return;
            }

            e.Cancel = true;
            _ = FlushThenCloseAsync();

            async Task FlushThenCloseAsync()
            {
                try
                {
                    using var timeout = new CancellationTokenSource(
                        TimeSpan.FromSeconds(20));
                    await coordinator.NotifyAppCloseAsync(timeout.Token);
                }
                catch (Exception ex)
                {
                    CrashLog.WriteCrash("desktop close sync", ex);
                }
                finally
                {
                    closeSyncDone = true;
                    mainWindow.Close();
                }
            }
        };
    }

    private void ShowFallback(Exception exception)
    {
        var message = BuildCrashMessage(exception);
        try
        {
            switch (ApplicationLifetime)
            {
                case IClassicDesktopStyleApplicationLifetime desktop:
                    desktop.MainWindow = new Window
                    {
                        Title = "Shiguang — startup failed",
                        Width = 900,
                        Height = 600,
                        Content = new CrashView(message)
                    };
                    break;
                case IActivityApplicationLifetime activityLifetime:
                    activityLifetime.MainViewFactory = () => new CrashView(message);
                    break;
                case ISingleViewApplicationLifetime singleViewPlatform:
                    singleViewPlatform.MainView = new CrashView(message);
                    break;
            }
        }
        catch (Exception fallbackException)
        {
            CrashLog.WriteCrash("ShowFallback", fallbackException);
        }
    }

    /// <summary>
    /// Phase 3 B3 idle auto-lock driver: every 30 seconds, when the
    /// diary's idle timeout has elapsed, the lock goes through the
    /// save ↔ lock coordinator (never a bare session lock, so an
    /// in-flight save drains first and a dirty editor defers with its
    /// notice). The timer is UI-threaded and best-effort — a failure
    /// here must never take the app down.
    /// </summary>
    private void StartDiaryIdleLockTimer()
    {
        try
        {
            var timer = new Avalonia.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(30),
            };
            timer.Tick += (_, _) =>
            {
                try
                {
                    var diarySession = _serviceProvider?.GetService<IDiaryEncryptionSession>();
                    var coordinator = _serviceProvider?.GetService<IDiaryLockCoordinator>();
                    if (diarySession is { IsUnlocked: true }
                        && coordinator is not null
                        && diarySession.IsAutoLockDue(DateTimeOffset.UtcNow))
                    {
                        _ = coordinator.RequestLockAsync(diarySession, DiaryLockReason.Auto);
                    }
                }
                catch
                {
                    // Best-effort idle lock; the next tick retries.
                }
            };
            timer.Start();
        }
        catch
        {
            // A timer that cannot start leaves idle auto-lock to the
            // encryption page's own countdown; background locking
            // above still applies.
        }
    }

    private static string BuildCrashMessage(Exception exception)
    {
        var previous = CrashLog.ReadCrashLog();
        var message = "This launch failed with:" + Environment.NewLine + exception;
        if (!string.IsNullOrWhiteSpace(previous))
        {
            message += Environment.NewLine + Environment.NewLine
                       + "===== accumulated crash.log =====" + Environment.NewLine
                       + previous;
        }

        return message;
    }
}
