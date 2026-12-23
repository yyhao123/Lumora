using Avalonia.Layout;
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

    private ContentControl _packageHost = new();
    private FileStream? _installationLock;
    private bool _packageBusy;

    public override void OnFrameworkInitializationCompleted()
    {
        string? requestedPackage = null;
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

        WireLifetime();
        StartDiaryIdleLockTimer();
        base.OnFrameworkInitializationCompleted();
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
        var previous = _packageHost.Content;
        _packageHost.Content = null;
        _packageHost = new ContentControl { IsEnabled = !_packageBusy, Content = previous };
        if (_mobileViewModel is { } model)
        {
            _mobileMainView = new MobileMainView { DataContext = model };
            _packageHost.Content = _mobileMainView;
        }

        return _packageHost;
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
        _packageHost.Content = new TextBlock { Text = DataPackageActionsView.Text("Preparing"), Margin = new Thickness(24) };
        try
        {
            var storage = StorageOptions.CreateDefault();
            _installationLock ??= DataPackageService.LockInstallation(storage.DataDirectory);
            FactoryResetService.WipePendingIfAny(storage.DataDirectory);
            storage = StorageOptions.CreateDefault();
            await Task.Run(() => new DataPackageService(storage).PrepareStartupAsync(password));
            ActivatePackage(BuildPackage(storage));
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
        var password = new TextBox
        {
            PasswordChar = '●',
            IsVisible = error is DataPackagePasswordRequiredException or ArgumentException,
        };
        password.PlaceholderText = error is DataPackagePasswordRequiredException { HasPassword: false }
            ? DataPackageActionsView.Text("NewPassword") : DataPackageActionsView.Text("ExistingPassword");
        var retry = new Button { Content = DataPackageActionsView.Text("Retry") };
        retry.Click += async (_, _) =>
        {
            var input = password.Text;
            password.Text = string.Empty;
            await StartPackageAsync(input);
        };
        var picker = new DataPackageActionsView { OpenOnly = true };
        _packageHost.Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = DataPackageActionsView.Text("OpenFailed"), FontSize = 22 },
                    new TextBlock { Text = DataPackageActionsView.DescribeError(error), TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    password, retry, picker,
                },
            },
        };
        if (error is not DataPackagePasswordRequiredException)
        {
            CrashLog.Step($"data-package: startup failed ({error.GetType().Name})");
        }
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
        ServiceProvider? next = null;
        try
        {
            _installationLock ??= DataPackageService.LockInstallation(oldStorage.DataDirectory);
            var packages = new DataPackageService(oldStorage);
            await Task.Run(() => packages.ValidateFile(path));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.WhenAll(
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
            var shell = BuildPackage(newStorage);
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

    private (ServiceProvider Provider, Control View, Func<bool> IsReady) BuildPackage(StorageOptions storage)
    {
        var provider = AppBootstrapper.BuildServiceProvider(storage);
        try
        {
            if (_desktopMainWindow is not null)
            {
                var model = provider.GetRequiredService<MainViewModel>();
                return (provider, new MainView { DataContext = model },
                    () => model.BookGateState is BookGateState.NoEncryption or BookGateState.Unlocked
                        or BookGateState.Deferred or BookGateState.Locking
                        && provider.GetService<SyncCoordinator>() is not { IsEditingSession: true });
            }

            var mobile = provider.GetRequiredService<MobileMainViewModel>();
            return (provider, new MobileMainView { DataContext = mobile }, () => IsMobileMainUiReady(mobile));
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    private void ActivatePackage((ServiceProvider Provider, Control View, Func<bool> IsReady) shell)
    {
        _serviceProvider = shell.Provider;
        _mobileViewModel = shell.View.DataContext as MobileMainViewModel;
        _mobileMainView = _mobileViewModel is null ? null : shell.View;
        _packageHost.Content = shell.View;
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
            _packageHost.IsEnabled = false;
            _ = FlushThenCloseAsync(provider);
        };

        async Task FlushThenCloseAsync(ServiceProvider provider)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var diary = provider.GetService<SyncCoordinator>();
            try
            {
                if (provider.GetService<ReaderSessionViewModel>() is { IsBookOpen: true } reader)
                {
                    await reader.CloseBookAsync();
                }

                while (provider.GetService<DiaryEditorViewModel>() is { IsSaving: true })
                {
                    await Task.Delay(50);
                }

                if (diary is { IsEnabled: true })
                {
                    await diary.NotifyAppCloseAsync(timeout.Token);
                }
            }
            catch (Exception ex)
            {
                CrashLog.WriteCrash("desktop close flush", ex);
            }

            try
            {
                await Task.WhenAll(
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

            closeDone = true;
            mainWindow.Close();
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
