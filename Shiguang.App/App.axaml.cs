using Avalonia.Layout;
using Avalonia.Media;
using Shiguang.App.Services;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Updates;
using Shiguang.App.Diagnostics;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;

namespace Shiguang.App;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private MobileMainViewModel? _mobileViewModel;
    private Control? _mobileMainView;
    private Window? _desktopMainWindow;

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

    // Startup surfaces use explicit colours, never theme resources
    // (2026-12-23 black screen): the single-package refactor
    // (bb3b0fb) dropped the old startup try/catch + CrashView
    // fallback, left the host ContentControl with no background,
    // set the preparing TextBlock OUTSIDE the try, and left
    // ShowPackageRecovery/CreateActivityHost unguarded — any
    // failure before the main view mounted (localization, lock
    // conflict, recovery construction) faulted a fire-and-forget
    // task and left a pure black screen with no log trail. Every
    // startup surface below is therefore visible by construction
    // and every startup step is guarded and logged.
    private static readonly IBrush StartupBackground = new SolidColorBrush(Color.Parse("#141618"));
    private static readonly IBrush StartupForeground = new SolidColorBrush(Color.Parse("#E6E8EA"));
    private static readonly IBrush StartupMuted = new SolidColorBrush(Color.Parse("#9BA1A5"));
    private static readonly IBrush StartupAccent = new SolidColorBrush(Color.Parse("#F59E0B"));

    private ContentControl _packageHost = CreatePackageHost();
    private FileStream? _installationLock;
    private bool _packageBusy;
    private DispatcherTimer? _preparingTimer;
    private DispatcherTimer? _preparingDelayTimer;
    private bool _preparingShown;
    private bool _shellActivated;

    private static ContentControl CreatePackageHost(Control? content = null) => new()
    {
        Background = StartupBackground,
        Content = content,
    };

    private readonly TaskCompletionSource _startupContent = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Android keeps its splash above the live SurfaceView while Avalonia renders.
    public async Task WaitForStartupFrameAsync(CancellationToken cancellationToken)
    {
        await _startupContent.Task.WaitAsync(cancellationToken);
        if (_mobileViewModel is { } model)
        {
            await model.FirstScreenReady.WaitAsync(cancellationToken);
        }

        // Drain queued bindings and layout before requesting the render-thread fence.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded, cancellationToken);
        var visual = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(_packageHost);
        if (visual is not null)
        {
            await visual.Compositor.RequestCompositionBatchCommitAsync().Rendered.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Localized startup text that can never throw or blank.</summary>
    private static string SafeText(string key, string fallback)
    {
        try
        {
            var text = DataPackageActionsView.Text(key);
            return string.IsNullOrWhiteSpace(text) || text == $"DataPackage.{key}"
                ? fallback
                : text;
        }
        catch
        {
            return fallback;
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        CrashLog.Step("OnFrameworkInitializationCompleted begin");
        string? requestedPackage = null;
        try
        {
            SchedulePreparingSurface();
            if (!OperatingSystem.IsAndroid())
            {
                _packageHost.Content = new Border { Background = StartupBackground };
            }
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                requestedPackage = desktop.Args?.FirstOrDefault(arg => new StorageOptions(arg).IsPackage);
                _desktopMainWindow = desktop.MainWindow = new MainWindow { Content = _packageHost };
                WireDesktopCloseSync(_desktopMainWindow);
                desktop.Exit += (_, _) => _installationLock?.Dispose();
            }
            else if (ApplicationLifetime is IActivityApplicationLifetime activity)
            {
                activity.MainViewFactory = CreateActivityHost;
            }
            else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            {
                singleView.MainView = _packageHost;
            }
            else
            {
                CrashLog.Step(
                    $"WARNING: unrecognized application lifetime: {ApplicationLifetime?.GetType().FullName ?? "null"}");
            }

            WireLifetime();
            StartDiaryIdleLockTimer();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("OnFrameworkInitializationCompleted", ex);
            ShowStartupFallback(ex);
            // Still register a host so the activity gets the visible
            // fallback instead of nothing.
            try
            {
                if (ApplicationLifetime is IActivityApplicationLifetime activity)
                {
                    activity.MainViewFactory = CreateActivityHost;
                }
                else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
                {
                    singleView.MainView = _packageHost;
                }
            }
            catch (Exception inner)
            {
                CrashLog.WriteCrash("OnFrameworkInitializationCompleted fallback host", inner);
            }
        }

        base.OnFrameworkInitializationCompleted();
        CrashLog.Step("OnFrameworkInitializationCompleted end");
        if (requestedPackage is { } path)
        {
            _ = OpenStartupPackageAsync(path);
        }
        else
        {
            _ = StartPackageAsync();
        }
    }

    private Control CreateActivityHost()
    {
        try
        {
            var previous = _packageHost.Content as Control;
            _packageHost.Content = null;
            _packageHost = CreatePackageHost(previous);
            _packageHost.IsEnabled = !_packageBusy;
            if (_mobileMainView is not null)
            {
                // Reuse the already-built shell view: recreating
                // MobileMainView re-inflates its ~4259-line XAML.
                _packageHost.Content = _mobileMainView;
            }
            else if (_mobileViewModel is { } model)
            {
                _mobileMainView = new MobileMainView { DataContext = model };
                _packageHost.Content = _mobileMainView;
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("CreateActivityHost", ex);
            _packageHost = CreatePackageHost(new CrashView(ex.ToString()));
            _startupContent.TrySetResult();
        }

        return _packageHost;
    }

    // Android has a native splash. Only expose progress for a prolonged migration or lock wait.
    private void SchedulePreparingSurface()
    {
        if (_preparingShown || _shellActivated)
        {
            return;
        }

        _preparingDelayTimer?.Stop();
        _preparingDelayTimer = new DispatcherTimer
        {
            Interval = OperatingSystem.IsAndroid() ? TimeSpan.FromSeconds(8) : TimeSpan.FromMilliseconds(700),
        };
        _preparingDelayTimer.Tick += (_, _) =>
        {
            _preparingDelayTimer?.Stop();
            if (!_shellActivated && !_preparingShown)
            {
                CrashLog.Step("data-package: startup slow, showing preparing surface");
                ShowPreparing();
            }
        };
        _preparingDelayTimer.Start();
    }

    private void ShowPreparing()
    {
        _preparingShown = true;
        var elapsed = new TextBlock
        {
            Foreground = StartupMuted,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var started = DateTimeOffset.UtcNow;
        void UpdateElapsed() => elapsed.Text =
            $"已等待 {(int)(DateTimeOffset.UtcNow - started).TotalSeconds} 秒…";
        UpdateElapsed();

        _packageHost.Content = new Border
        {
            Background = StartupBackground,
            Child = new StackPanel
            {
                Spacing = 14,
                Margin = new Thickness(32),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = "时光",
                        FontSize = 30,
                        FontWeight = FontWeight.Bold,
                        Foreground = StartupForeground,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    new TextBlock
                    {
                        Text = SafeText("Preparing", "正在准备时光数据包…"),
                        FontSize = 15,
                        Foreground = StartupForeground,
                        TextWrapping = TextWrapping.Wrap,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    new ProgressBar
                    {
                        IsIndeterminate = true,
                        Width = 220,
                        Height = 4,
                        Foreground = StartupAccent,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    elapsed,
                },
            },
        };

        _preparingTimer?.Stop();
        _preparingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _preparingTimer.Tick += (_, _) => UpdateElapsed();
        _preparingTimer.Start();
        _startupContent.TrySetResult();
    }

    private void StopPreparingTimer()
    {
        _preparingTimer?.Stop();
        _preparingTimer = null;
        _preparingDelayTimer?.Stop();
        _preparingDelayTimer = null;
        _preparingShown = false;
    }

    /// <summary>Last-resort visible surface; itself guarded.</summary>
    private void ShowStartupFallback(Exception error)
    {
        StopPreparingTimer();
        try
        {
            var retry = new Button
            {
                Content = SafeText("Retry", "重试"),
                Margin = new Thickness(16),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            retry.Click += async (_, _) => await StartPackageAsync();
            _packageHost.Content = new Border
            {
                Background = StartupBackground,
                Child = new DockPanel
                {
                    Children = { retry, new CrashView(error.ToString()) },
                },
            };
            DockPanel.SetDock(retry, Dock.Bottom);
        }
        catch (Exception inner)
        {
            CrashLog.WriteCrash("ShowStartupFallback", inner);
            try
            {
                _packageHost.Content = new CrashView(error.ToString());
            }
            catch
            {
                // Nothing left to try; the crash log holds the error.
            }
        }
        _startupContent.TrySetResult();
    }

    private async Task OpenStartupPackageAsync(string path)
    {
        try
        {
            await OpenPackageAsync(path);
        }
        catch (Exception error)
        {
            ShowPackageRecovery(error);
        }
    }

    private async Task StartPackageAsync(string? password = null)
    {
        if (_packageBusy)
        {
            return;
        }

        _packageBusy = true;
        try
        {
            // Preparing surface only if startup outlasts the
            // grace period (see SchedulePreparingSurface).
            SchedulePreparingSurface();
            CrashLog.Step("data-package: startup prepare begin");
            var startupWatch = System.Diagnostics.Stopwatch.StartNew();
            // Lock acquisition (with brief conflict retry), pending
            // factory-reset wipe and package preparation all run off
            // the UI thread: none of them may freeze the first frame.
            // The service provider (registrations + light wiring,
            // no database opens) builds IN PARALLEL with package
            // preparation instead of after it — sequentially they
            // stacked into the ~1 s black gap after the splash
            // (2026-12-23 video). Only view-model resolution waits
            // for preparation, so a migration/password failure
            // still surfaces before any shell touches the package;
            // the unused provider is then disposed.
            var storage = StorageOptions.CreateDefault();
            // Desktop shell only: start the AI-access IPC listener
            // the MCP bridge connects to. Explicit flag — storage is
            // always non-null here, so the bootstrapper cannot (and
            // must not) infer "real run" from it.
            var startAiIpcServer = _desktopMainWindow is not null;
            var providerTask = Task.Run(
                () => AppBootstrapper.BuildServiceProvider(
                    storage, startAiIpcServer: startAiIpcServer));
            StorageOptions prepared;
            try
            {
                prepared = await Task.Run(async () =>
                {
                    var options = StorageOptions.CreateDefault();
                    _installationLock ??= DataPackageService.LockInstallationWithRetry(options.DataDirectory);
                    FactoryResetService.WipePendingIfAny(options.DataDirectory);
                    options = StorageOptions.CreateDefault();
                    await new DataPackageService(options).PrepareStartupAsync(password)
                        .ConfigureAwait(false);
                    return options;
                });
            }
            catch
            {
                try
                {
                    (await providerTask.ConfigureAwait(false)).Dispose();
                }
                catch
                {
                    // Preparation failure is the one to surface.
                }

                throw;
            }

            storage = prepared;
            CrashLog.Step(
                $"data-package: startup prepare done in {startupWatch.ElapsedMilliseconds}ms; building shell");
            // Let the preparing surface actually present a frame
            // before the (UI-thread) shell construction: building
            // immediately could seize the UI thread before the
            // first Avalonia frame, so the splash fell through to
            // pure black with no preparing text (2026-12-23 video).
            if (_preparingShown)
            {
                await Dispatcher.UIThread.InvokeAsync(
                    () => { }, DispatcherPriority.Background);
                await Task.Delay(50);
            }
            ActivatePackage(await BuildPackageAsync(storage, providerTask));
            CrashLog.Step(
                $"data-package: shell activated in {startupWatch.ElapsedMilliseconds}ms total");
        }
        catch (Exception ex)
        {
            ShowPackageRecovery(ex);
        }
        finally
        {
            _packageHost.IsEnabled = true;
            _packageBusy = false;
        }
    }

    private void ShowPackageRecovery(Exception error)
    {
        StopPreparingTimer();
        if (error is not DataPackagePasswordRequiredException)
        {
            // Full crash record, not just a step line: the next
            // black-screen report must be diagnosable from the log.
            CrashLog.WriteCrash("data-package: startup failed", error);
        }

        try
        {
            var password = new TextBox
            {
                PasswordChar = '●',
                IsVisible = error is DataPackagePasswordRequiredException or ArgumentException,
            };
            password.PlaceholderText = error is DataPackagePasswordRequiredException { HasPassword: false }
                ? SafeText("NewPassword", "设置日记密码")
                : SafeText("ExistingPassword", "输入日记密码");
            var retry = new Button { Content = SafeText("Retry", "重试") };
            retry.Click += async (_, _) =>
            {
                var input = password.Text;
                password.Text = string.Empty;
                await StartPackageAsync(input);
            };
            var picker = new DataPackageActionsView { OpenOnly = true };
            string describe;
            try
            {
                describe = DataPackageActionsView.DescribeError(error);
            }
            catch
            {
                describe = error.Message;
            }

            _packageHost.Content = new Border
            {
                Background = StartupBackground,
                Child = new ScrollViewer
                {
                    Content = new StackPanel
                    {
                        Margin = new Thickness(24),
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = SafeText("OpenFailed", "无法打开时光数据包"),
                                FontSize = 22,
                                Foreground = StartupForeground,
                                TextWrapping = TextWrapping.Wrap,
                            },
                            new TextBlock
                            {
                                Text = describe,
                                Foreground = StartupForeground,
                                TextWrapping = TextWrapping.Wrap,
                            },
                            password, retry, picker,
                        },
                    },
                },
            };
        }
        catch (Exception inner)
        {
            // Recovery construction itself failed (e.g. localization
            // or picker): fall back to the code-only crash surface
            // instead of leaving the preparing/black host up.
            CrashLog.WriteCrash("ShowPackageRecovery", inner);
            ShowStartupFallback(error);
        }
        _startupContent.TrySetResult();
    }

    internal StorageOptions PackageStorage =>
        _serviceProvider?.GetRequiredService<StorageOptions>() ?? StorageOptions.CreateDefault();

    internal async Task OpenPackageAsync(string path)
    {
        if (_packageBusy)
        {
            throw new InvalidOperationException(DataPackageActionsView.Text("Busy"));
        }

        var current = _serviceProvider;
        var editor = current?.GetService<DiaryEditorViewModel>();
        if (editor is { IsDirty: true } or { IsSaving: true })
        {
            throw new InvalidOperationException(DataPackageActionsView.Text("Editing"));
        }

        if (current?.GetService<DiaryBulkEncryptionJob>()?.State == DiaryBulkJobState.Running)
        {
            throw new InvalidOperationException(DataPackageActionsView.Text("EncryptionRunning"));
        }

        if (current?.GetService<SyncSettingsViewModel>() is { IsBusy: true })
        {
            throw new InvalidOperationException(DataPackageActionsView.Text("SyncRunning"));
        }

        var oldStorage = PackageStorage;
        var newStorage = new StorageOptions(Path.GetFullPath(path)) { ApplicationDirectory = oldStorage.DataDirectory };
        if (current is not null && File.Exists(oldStorage.DatabasePath)
            && string.Equals(oldStorage.DatabasePath, newStorage.DatabasePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return;
        }

        _packageBusy = true;
        _packageHost.IsEnabled = false;
        var diarySync = current?.GetService<SyncCoordinator>();
        var accountingSync = current?.GetService<AccountingSyncCoordinator>();
        var vaultSync = current?.GetService<VaultSyncCoordinator>();
        var unifiedSync = current?.GetService<UnifiedSyncCoordinator>();
        ServiceProvider? next = null;
        try
        {
            if (_installationLock is null)
            {
                _installationLock = await Task.Run(
                    () => DataPackageService.LockInstallationWithRetry(oldStorage.DataDirectory));
            }
            var packages = new DataPackageService(oldStorage);
            await Task.Run(() => packages.ValidateFile(path));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            unifiedSync?.AdvanceBindingGeneration();
            await Task.WhenAll(
                unifiedSync?.CancelActiveRoundAsync(timeout.Token) ?? Task.CompletedTask,
                diarySync?.PauseForPackageSwitchAsync(timeout.Token) ?? Task.CompletedTask,
                accountingSync?.PauseForPackageSwitchAsync(timeout.Token) ?? Task.CompletedTask,
                vaultSync?.PauseForPackageSwitchAsync(timeout.Token) ?? Task.CompletedTask);

            if (editor is { IsDirty: true } or { IsSaving: true })
            {
                throw new InvalidOperationException(DataPackageActionsView.Text("Editing"));
            }

            if (current?.GetService<ReaderSessionViewModel>() is { IsBookOpen: true } reader)
            {
                await reader.CloseBookAsync();
            }

            await Task.Run(() => new DataPackageService(newStorage).PrepareStartupAsync());
            var shell = await BuildPackageAsync(newStorage);
            next = shell.Provider;
            current?.GetService<IDiaryEncryptionSession>()?.Lock();
            current?.GetService<IVaultSession>()?.Lock();
            var index = current?.GetService<DiarySearchIndexRebuildJob>();
            if (index is not null)
            {
                await index.WaitForCurrentRunAsync();
            }
            if (current?.GetService<SqliteDiaryRepository>() is { } previousDiary)
            {
                await previousDiary.PendingLockClearTask;
            }

            await Task.Run(() => packages.SelectForStartup(path));
            ActivatePackage(shell);
            next = null;
            if (current is not null)
            {
                try
                {
                    await current.DisposeAsync();
                }
                catch (Exception ex)
                {
                    CrashLog.WriteCrash("data-package: retiring old shell", ex);
                }
            }
        }
        catch
        {
            if (ReferenceEquals(_serviceProvider, current))
            {
                diarySync?.ResumeAfterPackageSwitchFailure();
                accountingSync?.ResumeAfterPackageSwitchFailure();
                vaultSync?.ResumeAfterPackageSwitchFailure();
            }

            if (next is not null)
            {
                await next.DisposeAsync();
            }

            throw;
        }
        finally
        {
            _packageHost.IsEnabled = true;
            _packageBusy = false;
        }
    }

    // Shell construction split: package preparation and service
    // provider construction run off the UI thread (in parallel
    // during startup), while ViewModel resolution and View
    // creation run on the UI thread. Resolving MainViewModel /
    // MobileMainViewModel inside Task.Run left their captured
    // SynchronizationContext null and started InitializeAsync on
    // the thread pool, causing Avalonia cross-thread crashes in
    // DiaryEditorView when the desktop shell auto-selected the
    // first diary entry. Android still keeps lazy editor creation
    // (EnsureEditorView) and deferred secondary surface loading.
    private async Task<(ServiceProvider Provider, Control View, Func<bool> IsReady)>
        BuildPackageAsync(StorageOptions storage, Task<ServiceProvider>? providerTask = null)
    {
        var built = 0;
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 12 && Volatile.Read(ref built) == 0; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                if (Volatile.Read(ref built) == 0)
                {
                    CrashLog.Step(
                        $"data-package: WATCHDOG shell still building after {(i + 1) * 5}s");
                }
            }
        });
        try
        {
            var desktop = _desktopMainWindow is not null;
            var providerWatch = System.Diagnostics.Stopwatch.StartNew();
            var provider = providerTask is not null
                ? await providerTask.ConfigureAwait(true)
                : await Task.Run(() =>
                {
                    CrashLog.Step("data-package: building service provider (background)");
                    // Package-switch fallback build: same explicit
                    // desktop IPC opt-in as the parallel startup
                    // build. The new provider's listener displaces
                    // the current one on the shared endpoint; if the
                    // switch fails and this provider is disposed, the
                    // old listener is restored (AiIpcServer stack).
                    return AppBootstrapper.BuildServiceProvider(
                        storage, startAiIpcServer: desktop);
                }).ConfigureAwait(true);
            CrashLog.Step(
                $"data-package: provider ready in {providerWatch.ElapsedMilliseconds}ms; resolving shell view model on UI thread");

            object model;
            Control view;
            Func<bool> isReady;
            try
            {
                if (desktop)
                {
                    // Desktop resolves MainViewModel and creates MainView
                    // on the UI thread so captured SynchronizationContext
                    // matches the UI thread (prevents cross-thread crashes
                    // in DiaryEditorView when auto-selecting the first entry).
                    (model, view, isReady) = await CreateShellOnUiThreadAsync(provider, desktop: true);
                }
                else
                {
                    // Android MUST resolve MobileMainViewModel off the UI
                    // thread (restores the verified d6bb949/7dadbfe startup
                    // split): resolving ~40 view-models and their synchronous
                    // SQLite startup queries on the UI thread froze/black-
                    // screened Android while the splash waited for the first
                    // frame. Only MobileMainView inflation runs on UI thread.
                    model = await Task.Run(() =>
                    {
                        var vmWatch = System.Diagnostics.Stopwatch.StartNew();
                        var resolved = provider.GetRequiredService<MobileMainViewModel>();
                        CrashLog.Step(
                            $"data-package: mobile shell view model resolved (background) in {vmWatch.ElapsedMilliseconds}ms");
                        return resolved;
                    }).ConfigureAwait(true);
                    (model, view, isReady) = await CreateMobileViewOnUiThreadAsync(
                        (MobileMainViewModel)model);
                }
            }
            catch
            {
                provider.Dispose();
                throw;
            }

            return (provider, view, isReady);
        }
        finally
        {
            Volatile.Write(ref built, 1);
        }
    }

    private static Task<(object Model, Control View, Func<bool> IsReady)>
        CreateShellOnUiThreadAsync(ServiceProvider provider, bool desktop)
    {
        (object, Control, Func<bool>) Build()
        {
            var vmWatch = System.Diagnostics.Stopwatch.StartNew();
            object model = desktop
                ? provider.GetRequiredService<MainViewModel>()
                : provider.GetRequiredService<MobileMainViewModel>();
            CrashLog.Step(
                $"data-package: shell view model resolved on UI thread in {vmWatch.ElapsedMilliseconds}ms");

            var viewWatch = System.Diagnostics.Stopwatch.StartNew();
            Control view;
            Func<bool> isReady;
            if (model is MainViewModel main)
            {
                view = new MainView { DataContext = main };
                isReady = () => main.BookGateState is BookGateState.NoEncryption or BookGateState.Unlocked
                        or BookGateState.Deferred or BookGateState.Locking
                    && provider.GetService<SyncCoordinator>() is not { IsEditingSession: true };
            }
            else
            {
                var mobile = (MobileMainViewModel)model;
                view = new MobileMainView { DataContext = mobile };
                isReady = () => IsMobileMainUiReady(mobile);
            }

            CrashLog.Step(
                $"data-package: shell view created on UI thread in {viewWatch.ElapsedMilliseconds}ms");
            return (model, view, isReady);
        }

        return Dispatcher.UIThread.CheckAccess()
            ? Task.FromResult(Build())
            : Dispatcher.UIThread.InvokeAsync(Build).GetTask();
    }

    private static Task<(object Model, Control View, Func<bool> IsReady)>
        CreateMobileViewOnUiThreadAsync(MobileMainViewModel mobile)
    {
        (object, Control, Func<bool>) Build()
        {
            var viewWatch = System.Diagnostics.Stopwatch.StartNew();
            Control view = new MobileMainView { DataContext = mobile };
            CrashLog.Step(
                $"data-package: mobile shell view created on UI thread in {viewWatch.ElapsedMilliseconds}ms");
            return (mobile, view, () => IsMobileMainUiReady(mobile));
        }

        return Dispatcher.UIThread.CheckAccess()
            ? Task.FromResult(Build())
            : Dispatcher.UIThread.InvokeAsync(Build).GetTask();
    }

    private void ActivatePackage((ServiceProvider Provider, Control View, Func<bool> IsReady) shell)
    {
        _shellActivated = true;
        StopPreparingTimer();
        _serviceProvider = shell.Provider;
        _mobileViewModel = shell.View.DataContext as MobileMainViewModel;
        _mobileMainView = _mobileViewModel is null ? null : shell.View;
        _packageHost.Content = shell.View;
        _startupContent.TrySetResult();
        _ = shell.Provider.GetRequiredService<Theming.AppThemeService>().InitializeAsync();
        StartUpdatePrompt(() => _desktopMainWindow ?? _mobileMainView,
            () => ReferenceEquals(shell.Provider, _serviceProvider) && shell.IsReady());
    }

    private void WireLifetime()
    {
        if (ApplicationLifetime is not IActivatableLifetime lifetime)
        {
            return;
        }

        lifetime.Deactivated += (_, e) =>
        {
            if (e.Kind != ActivationKind.Background || _serviceProvider is not { } provider)
            {
                return;
            }

            provider.GetService<IVaultSession>()?.NotifyBackgrounded(DateTimeOffset.UtcNow);
            provider.GetService<IDiaryEncryptionSession>()?.NotifyBackgrounded(DateTimeOffset.UtcNow);
            provider.GetService<SyncCoordinator>()?.NotifyBackgrounded();
            _mobileViewModel?.NotifyBackgrounded();
            if (provider.GetService<ReaderSessionViewModel>() is { IsBookOpen: true } reader)
            {
                _ = reader.NotifyBackgroundedAsync();
            }
        };
        lifetime.Activated += (_, _) =>
        {
            if (_packageBusy || _serviceProvider is not { } provider)
            {
                return;
            }

            if (provider.GetService<SyncCoordinator>() is { } sync)
            {
                _ = sync.NotifyForegroundAsync();
            }

            provider.GetService<IVaultSession>()?.CheckForegrounded(DateTimeOffset.UtcNow);
            var diary = provider.GetService<IDiaryEncryptionSession>();
            if (diary is { IsUnlocked: true } && diary.IsAutoLockDue(DateTimeOffset.UtcNow)
                && provider.GetService<IDiaryLockCoordinator>() is { } coordinator)
            {
                _ = coordinator.RequestLockAsync(diary, DiaryLockReason.Auto);
            }
        };
    }

    private static bool IsMobileMainUiReady(MobileMainViewModel viewModel) =>
        viewModel.AppLock.IsInitialized
        && !viewModel.AppLock.IsLocked
        && viewModel.ShowBookContent
        && !viewModel.IsBookSetupWizardOpen
        && !viewModel.Editor.IsEditorOpen
        && !viewModel.IsVaultOpen
        && !viewModel.IsTerminalOpen
        && !viewModel.IsAiChatOpen;

    /// <summary>
    /// Daily update check + new-version prompt (approved mockup
    /// 2026-12-21). The check itself runs at startup, at most once
    /// per local day and silent on failure; the prompt waits until
    /// the main UI is actually reached — never over PIN/book login
    /// and never mid-edit — and claims its one slot for the day
    /// before showing, so “稍后” means tomorrow. Off switch = zero
    /// requests and no prompt.
    /// </summary>
    private void StartUpdatePrompt(Func<Control?> host, Func<bool> isMainUiReady)
    {
        var updateCheck = _serviceProvider?.GetService<IUpdateCheckService>();
        if (updateCheck is null)
        {
            return;
        }

        _ = ShowUpdatePromptWhenReadyAsync(_serviceProvider!, updateCheck, host, isMainUiReady);
    }

    private async Task ShowUpdatePromptWhenReadyAsync(
        ServiceProvider provider, IUpdateCheckService updateCheck,
        Func<Control?> host,
        Func<bool> isMainUiReady)
    {
        try
        {
            var update = await updateCheck.CheckAsync();
            if (update is null)
            {
                return;
            }

            while (ReferenceEquals(provider, _serviceProvider))
            {
                var shown = false;
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (!isMainUiReady() || host() is not { } control)
                    {
                        return;
                    }

                    var overlay = OverlayLayer.GetOverlayLayer(control);
                    if (overlay is null)
                    {
                        return;
                    }

                    // Re-check the switch at show time: turning it
                    // off while waiting must suppress the prompt.
                    if (await updateCheck.CheckAsync() is null
                        || !await updateCheck.TryClaimPromptAsync())
                    {
                        shown = true; // Claimed already today / disabled: done.
                        return;
                    }

                    var linkService = _serviceProvider?
                        .GetService<IExternalLinkService>();
                    var versionService = _serviceProvider?
                        .GetService<IAppVersionService>();
                    UpdatePromptView? prompt = null;
                    var viewModel = new UpdatePromptViewModel(
                        update,
                        versionService?.DisplayVersion ?? string.Empty,
                        async () =>
                        {
                            if (linkService is not null)
                            {
                                await linkService.OpenUrlAsync(
                                    UpdatePromptViewModel.OfficialDownloadUrl);
                            }
                        },
                        () =>
                        {
                            if (prompt is not null)
                            {
                                overlay.Children.Remove(prompt);
                            }
                        });
                    prompt = new UpdatePromptView
                    {
                        DataContext = viewModel,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
                    };
                    overlay.Children.Add(prompt);
                    shown = true;
                });

                if (shown)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("update prompt", ex);
        }
    }

    /// <summary>
    /// Drain local saves before checking for pending uploads.
    /// Unfinished uploads stay pending for the next session.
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
            if (_packageBusy)
            {
                return;
            }

            var coordinator = _serviceProvider
                ?.GetService<Services.SyncCoordinator>();
            if (coordinator is not null)
            {
                _ = coordinator.NotifyForegroundAsync();
            }
        };

        var closeDone = false;
        var closing = false;
        mainWindow.Closing += (_, e) =>
        {
            if (e.Cancel || closeDone || _serviceProvider is not { } provider
                || !File.Exists(provider.GetRequiredService<StorageOptions>().DatabasePath))
            {
                return;
            }

            e.Cancel = true;
            if (closing || _packageBusy)
            {
                return;
            }

            closing = true;
            mainWindow.Hide();
            _ = FlushThenCloseAsync(provider);
        };

        async Task FlushThenCloseAsync(ServiceProvider provider)
        {
            var diary = provider.GetService<SyncCoordinator>();
            try
            {
                if (provider.GetService<ReaderSessionViewModel>() is { IsBookOpen: true } reader)
                {
                    await reader.CloseBookAsync();
                }

                if (provider.GetService<DiaryEditorViewModel>() is { } editor)
                {
                    await editor.WaitForPendingSavesAsync();
                }

                if (diary is not null)
                {
                    await diary.FlushPendingOnDesktopCloseAsync();
                }
            }
            catch (Exception ex)
            {
                CrashLog.WriteCrash("desktop close flush", ex);
            }

            try
            {
                var unified = provider.GetService<UnifiedSyncCoordinator>();
                unified?.AdvanceBindingGeneration();
                await Task.WhenAll(
                    unified?.CancelActiveRoundAsync(CancellationToken.None) ?? Task.CompletedTask,
                    diary?.PauseForPackageSwitchAsync(CancellationToken.None) ?? Task.CompletedTask,
                    provider.GetService<AccountingSyncCoordinator>()?.PauseForPackageSwitchAsync(CancellationToken.None) ?? Task.CompletedTask,
                    provider.GetService<VaultSyncCoordinator>()?.PauseForPackageSwitchAsync(CancellationToken.None) ?? Task.CompletedTask);
                provider.GetService<IDiaryEncryptionSession>()?.Lock();
                provider.GetService<IVaultSession>()?.Lock();
                if (provider.GetService<SqliteDiaryRepository>() is { } repository)
                {
                    await repository.PendingLockClearTask;
                }
            }
            catch (Exception ex)
            {
                CrashLog.WriteCrash("desktop close background work", ex);
            }

            // A clean shutdown can complete synchronously inside Closing.
            Dispatcher.UIThread.Post(() =>
            {
                closeDone = true;
                mainWindow.Close();
            });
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

}
