using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.Core.Services;
using Shiguang.App.Diagnostics;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;

namespace Shiguang.App;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;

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
            var themeService = _serviceProvider.GetService<Theming.AppThemeService>();
            if (themeService is not null)
            {
                _ = themeService.InitializeAsync();
                CrashLog.Step("theme service initializing");
            }

            // Vault background policy: when the app leaves the
            // foreground the session starts its background clock (and
            // the still-visible surface is already behind FLAG_SECURE
            // while the vault overlay is open); on return, a stay
            // longer than the grace period locks the vault. Desktop
            // lifetimes do not implement IActivatableLifetime, so this
            // is a no-op there.
            if (ApplicationLifetime is IActivatableLifetime activatableLifetime)
            {
                var vaultSession = _serviceProvider.GetRequiredService<IVaultSession>();
                // Avalonia reports backgrounding through Deactivated
                // (Kind == Background); every Activated event means the
                // app is back in the foreground.
                activatableLifetime.Deactivated += (_, e) =>
                {
                    if (e.Kind == ActivationKind.Background)
                    {
                        vaultSession.NotifyBackgrounded(DateTimeOffset.UtcNow);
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
                    vaultSession.CheckForegrounded(DateTimeOffset.UtcNow);
            }

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
                CrashLog.Step("MainViewModel resolved");
                desktop.MainWindow = new MainWindow
                {
                    DataContext = mainViewModel
                };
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
                CrashLog.Step("MobileMainViewModel resolved");
                activityLifetime.MainViewFactory = () => CreateMobileMainView(mobileViewModel);
                CrashLog.Step("activity MainViewFactory registered");
            }
            else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
            {
                var mobileViewModel = _serviceProvider.GetRequiredService<MobileMainViewModel>();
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
