using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nexstrap.Core;
using Nexstrap.Services.Appearance;
using Nexstrap.Services.Configuration;
using Nexstrap.Services.Dialogs;
using Nexstrap.Services.Discord;
using Nexstrap.Services.FastFlags;
using Nexstrap.Services.Integrations;
using Nexstrap.Services.Logging;
using Nexstrap.Services.Navigation;
using Nexstrap.Services.Notifications;
using Nexstrap.Services.Performance;
using Nexstrap.Services.Roblox;
using Nexstrap.Services.Setup;
using Nexstrap.Services.Shell;
using Nexstrap.Services.Updates;
using Nexstrap.ViewModels;
using Nexstrap.ViewModels.Pages;
using Nexstrap.Views;

namespace Nexstrap;

public partial class App : Application
{
    private ServiceProvider? _services;
    private ILogger<App>? _logger;
    private EventWaitHandle? _showRequests;

    private static string ShowRequestName => AppInfo.IsDev ? @"Local\Nexstrap.Dev.ShowWindow" : @"Local\Nexstrap.ShowWindow";

    public static IServiceProvider Services => ((App)Current)._services
        ?? throw new InvalidOperationException("Services are not initialised yet.");

    /// <summary>Parsed command line, available to any component.</summary>
    public static StartupOptions Options { get; private set; } = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Options = StartupOptions.Parse(e.Args);
        // The new look (see NewLook). Added last, so its styles replace the normal ones.
        if (NewLook.Styles)
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Resources/Styles/Revamp.xaml", UriKind.Relative) });

        AppInfo.Paths.EnsureCreated();
        _services = ConfigureServices();
        _logger = _services.GetRequiredService<ILogger<App>>();
        HookGlobalExceptionHandlers();
        BindingErrorListener.Attach(_services.GetRequiredService<ILogger<BindingErrorListener>>());

        _logger.LogInformation("{App} {Version} starting on {OS} (.NET {Runtime})",
            AppInfo.Name, AppInfo.VersionString, Environment.OSVersion, Environment.Version);

        var settings = _services.GetRequiredService<ISettingsService>();
        LowEndMode.Set(settings.Current.Launcher.LowEndMode);
        if (NewLook.Styles)
        {
            // The new look's text shadow: dark behind light text, a soft light glow behind dark text.
            var appearance = _services.GetRequiredService<IAppearanceService>();
            void UpdateTextShadow() => Resources["Revamp.TextShadow"] = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = appearance.Current.Theme == Nexstrap.Models.AppTheme.Light ? System.Windows.Media.Colors.White : System.Windows.Media.Colors.Black,
                BlurRadius = 12,
                ShadowDepth = 0,
                Opacity = appearance.Current.Theme == Nexstrap.Models.AppTheme.Light ? 0.9 : 0.85,
                RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance,
            };
            UpdateTextShadow();
            appearance.Changed += (_, _) => Dispatcher.BeginInvoke(UpdateTextShadow);
        }
        _services.GetRequiredService<IThemeService>().Apply(settings.Current.Appearance);
        Loc.Apply(settings.Current.Language);
        Resources["App.Scale"] = Math.Clamp(settings.Current.Window.Scale, 0.8, 1.5);

        var install = _services.GetRequiredService<IInstallService>();
        if (Options.Uninstall)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            RunUninstall(install);
            Shutdown();
            return;
        }
        install.SyncInstalledVersion();

        // Created eagerly so they're listening for Roblox sessions from the start.
        _services.GetRequiredService<IRichPresenceService>();
        _services.GetRequiredService<ICompanionAppService>();
        _services.GetRequiredService<IPlayHistoryService>();
        _services.GetRequiredService<ILastServerService>();
        _services.GetRequiredService<IServerRegionService>();
        _services.GetRequiredService<IGameJoinAlerts>();
        // The history first, so a crash is saved before the alert waits for an answer.
        _services.GetRequiredService<ICrashHistory>();
        _services.GetRequiredService<ICrashAlerts>();
        _services.GetRequiredService<IPlayReminder>();
        _services.GetRequiredService<ISessionSummary>();
        _services.GetRequiredService<IDailyLimit>();
        _services.GetRequiredService<IGameProfileService>();
        _services.GetRequiredService<Services.Clips.IClipService>();
        _services.GetRequiredService<ISessionComforts>();
        _services.GetRequiredService<IBackgroundMute>();
        _services.GetRequiredService<PerformanceOverlayService>().Start();
        _services.GetRequiredService<Nexstrap.Services.Maintenance.GlobalDowntimeService>().Start();
        // Old exe and downloaded update files from a previous self-update.
        _services.GetRequiredService<IUpdateInstaller>().CleanUpAfterUpdate();

        // Windows hands us roblox:/roblox-player: links when Nexstrap is the registered handler.
        if (Options.Positional.FirstOrDefault(RobloxLinks.IsLaunchUri) is { } launchUri)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = HandleLaunchLinkAsync(launchUri);
            return;
        }

        var downtime = _services.GetRequiredService<Nexstrap.Services.Maintenance.GlobalDowntimeService>();
        await downtime.RefreshAsync();
        var offerSetup = !downtime.IsEnabled && !AppInfo.IsDev && install.ShouldOfferSetup(Options);
        if (offerSetup && !RunSetup())
            return;

        if (Options.CapturePath is null && !TakeOverFromRunningCopy(canHandOver: !offerSetup && Options is { StartPage: null, JustUpdated: false }))
        {
            Shutdown();
            return;
        }

        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        var shell = _services.GetRequiredService<MainWindowViewModel>();
        if (downtime.IsEnabled) shell.NavigateToStartPage("Welcome");
        else shell.NavigateToStartPage(Options.StartPage);
        if (Options.CapturePath is null) _services.GetRequiredService<ITrayService>().Show();
        if (Options.CapturePath is null) _services.GetRequiredService<IRobloxAutoUpdater>().Start();
        if (Options.CapturePath is null && settings.Current.Launcher.GlobalHotkeys) _services.GetRequiredService<IHotkeyService>().Apply(true);
        if (!Options.Tray) window.Show();
        _ = StartupPromptsAsync(shell);
        // Roblox update notifications shouldn't depend on Home being the first page opened.
        _ = _services.GetRequiredService<IRobloxClientService>().RefreshAsync();

        if (settings.Current.Launcher.CleanOldFilesOnStart)
        {
            var cleanup = _services.GetRequiredService<Nexstrap.Services.Maintenance.ICleanupService>();
            _ = Task.Run(cleanup.CleanOldFiles);
        }
    }

    /// <summary>
    /// A copy waiting in the tray has no window to click, so starting Nexstrap again brings it forward
    /// instead of opening a second copy. Returns false if this copy handed over and should exit.
    /// </summary>
    private bool TakeOverFromRunningCopy(bool canHandOver)
    {
        _showRequests = new EventWaitHandle(false, EventResetMode.AutoReset, ShowRequestName, out var first);
        if (!first && canHandOver)
        {
            _showRequests.Set();
            return false;
        }

        ThreadPool.RegisterWaitForSingleObject(_showRequests,
            (_, _) => Dispatcher.BeginInvoke(ShowMainWindow), null, Timeout.Infinite, executeOnlyOnce: false);
        return true;
    }

    public void ShowMainWindow()
    {
        if (MainWindow is not { } window) return;
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        // Windows won't always let a background app take focus; this brings it above other windows.
        window.Topmost = true;
        window.Topmost = false;
        ShowStartupQuestions();
    }

    private bool _updateOffered;

    /// <summary>The update check runs first, so the two questions never appear on top of each other.</summary>
    private async Task StartupPromptsAsync(MainWindowViewModel shell)
    {
        await shell.CheckForUpdatesOnLaunchAsync();
        if (_services?.GetRequiredService<Nexstrap.Services.Maintenance.GlobalDowntimeService>().IsEnabled == true) return;
        if (Options.CapturePath is not null) return;
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        ShowStartupQuestions();
    }

    private void ShowStartupQuestions()
    {
        if (!OfferUpdateOnce()) AskForNameOnce();
    }

    /// <summary>Returns true if an update has started.</summary>
    private bool OfferUpdateOnce()
    {
        var result = _services!.GetRequiredService<IUpdateService>().LastResult;
        if (!UpdatePrompt.ShouldOffer(result, _updateOffered, MainWindow is { IsVisible: true })) return false;
        _updateOffered = true;

        var dialogs = _services!.GetRequiredService<IDialogService>();
        if (!dialogs.Confirm(Loc.Get("Update.Prompt.Title"), Loc.Format("Update.Prompt.Text", result!.LatestVersion!, AppInfo.VersionString),
                Loc.Get("Home.UpdateNow"), Loc.Get("Appearance.Later")))
            return false;

        _services!.GetRequiredService<INavigationService>().ShowUpdates();
        var install = _services!.GetRequiredService<HomeViewModel>().InstallUpdateCommand;
        if (!install.CanExecute(null)) return false;
        install.Execute(null);
        return true;
    }

    /// <summary>Shown one time after updating or installing, the first time the window is on screen.</summary>
    private void AskForNameOnce()
    {
        var settings = _services!.GetRequiredService<ISettingsService>();
        if (settings.Current.Welcome.NameAsked || MainWindow is not { IsVisible: true }) return;

        settings.Current.Welcome.NameAsked = true;
        settings.Save();

        var answer = _services!.GetRequiredService<IDialogService>().Ask(Loc.Get("Welcome.Name.Title"), Loc.Get("Welcome.Name.Text"),
            Loc.Get("Welcome.Name.Save"), Loc.Get("Welcome.Name.Skip"), WelcomeName.MaxLength,
            text => NameFilter.IsAllowed(text) ? null : Loc.Get("Welcome.Name.NotAllowed"));
        if (WelcomeName.Clean(answer) is { } name)
        {
            settings.Current.Welcome.Name = name;
            settings.Save();
        }

        // Only people who hadn't seen this question are new, so only they get the tour.
        ShowTour();
    }

    /// <summary>A few short steps that also open each page. Replayed from About.</summary>
    public void ShowTour()
    {
        var dialogs = _services!.GetRequiredService<IDialogService>();
        var navigation = _services!.GetRequiredService<INavigationService>();
        var steps = new (Type Page, string Key)[] { (typeof(HomeViewModel), "Tour.Home"), (typeof(GamesViewModel), "Tour.Games"), (typeof(AppearanceViewModel), "Tour.Look") };
        foreach (var (page, key) in steps)
        {
            navigation.NavigateTo(page);
            if (!dialogs.Confirm(Loc.Get(key), Loc.Get(key + ".Text"), Loc.Get("Tour.Next"), Loc.Get("Tour.Skip"))) return;
        }
        dialogs.Confirm(Loc.Get("Tour.Find"), Loc.Get("Tour.Find.Text"), Loc.Get("Tour.Done"), Loc.Get("Tour.Skip")); // either button just closes it
    }

    /// <summary>Shows setup. Returns true if this copy should carry on and open normally.</summary>
    private bool RunSetup()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var setup = _services!.GetRequiredService<SetupViewModel>();
        new SetupWindow(setup).ShowDialog();

        if (setup.Outcome == SetupOutcome.RunPortable)
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            return true;
        }

        if (setup.Outcome == SetupOutcome.OpenInstalled)
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setup.InstalledExe) { UseShellExecute = false })?.Dispose();
        Shutdown();
        return false;
    }

    private void RunUninstall(IInstallService install)
    {
        var dialogs = _services!.GetRequiredService<IDialogService>();
        if (!install.IsRunningInstalledCopy)
        {
            dialogs.Show(Loc.Get("Uninstall.NotInstalled.Title"), Loc.Get("Uninstall.NotInstalled.Text"));
            return;
        }
        if (install.IsAnotherCopyRunning())
        {
            dialogs.Show(Loc.Get("Uninstall.Running.Title"), Loc.Get("Uninstall.Running.Text"), DialogKind.Warning);
            return;
        }
        if (!dialogs.Confirm(Loc.Get("Uninstall.Title"), Loc.Get("Uninstall.Text"), Loc.Get("Uninstall.Confirm")))
            return;

        var deleteData = dialogs.Confirm(Loc.Get("Uninstall.Data.Title"), Loc.Get("Uninstall.Data.Text"),
            Loc.Get("Uninstall.Data.Delete"), Loc.Get("Uninstall.Data.Keep"), cancelIsDefault: true);
        try
        {
            install.Uninstall(deleteData);
            dialogs.Show(Loc.Get("Uninstall.Done.Title"), Loc.Get("Uninstall.Done.Text"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            _logger?.LogError(ex, "Uninstall failed");
            dialogs.Show(Loc.Get("Uninstall.Failed.Title"), ex.Message, DialogKind.Error);
        }
    }

    /// <summary>Launches a link without showing the main window, then exits.</summary>
    private async Task HandleLaunchLinkAsync(string uri)
    {
        var services = Services;
        var dialogs = services.GetRequiredService<IDialogService>();
        var logger = services.GetRequiredService<ILogger<App>>();
        logger.LogInformation("Handling launch link {Link}", RobloxLinks.Redact(uri));
        try
        {
            var downtime = services.GetRequiredService<Nexstrap.Services.Maintenance.GlobalDowntimeService>();
            await downtime.RefreshAsync();
            if (downtime.IsEnabled)
            {
                logger.LogInformation("Blocked a Roblox protocol launch because global maintenance is active");
                return;
            }

            var client = services.GetRequiredService<IRobloxClientService>();
            await client.RefreshAsync(checkLatest: false);

            if (client.State.Preferred is not { } installation)
            {
                dialogs.Show(Loc.Get("App.RobloxIsntInstalled"),
                    Loc.Get("App.OpenNexstrapAndChooseInstallRoblox"), DialogKind.Warning);
                return;
            }

            var launchedAt = DateTime.UtcNow;
            var result = services.GetRequiredService<IRobloxLauncher>().LaunchUri(installation, uri);
            if (!result.Success)
            {
                dialogs.Show(Loc.Get("App.RobloxDidntStart"), result.Message, DialogKind.Error);
                return;
            }

            if (result.ProcessId is { } pid)
            {
                // Tracking starts companion apps; staying alive keeps Rich Presence up and lets us close them later.
                var session = services.GetRequiredService<IRobloxSessionService>();
                session.Track(pid, launchedAt);
                if (services.GetRequiredService<IRichPresenceService>().KeepsRunningDuringSession
                    || services.GetRequiredService<ICompanionAppService>().NeedsToWatchSession
                    || services.GetRequiredService<IPlayHistoryService>().IsRecording)
                    await session.WaitForEndAsync();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Launch link failed");
            dialogs.Show(Loc.Get("App.RobloxDidntStart"), Loc.Get("App.SomethingWentWrongWhileStartingRoblox"), DialogKind.Error, ex.ToString());
        }
        finally
        {
            Shutdown();
        }
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        var fileLogger = new FileLoggerProvider(AppInfo.Paths.Logs);
        services.AddSingleton(fileLogger);
        services.AddLogging(b => b.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(fileLogger));

        // Core services
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IAppearanceService, AppearanceService>();
        services.AddSingleton<IFontCatalog, FontCatalog>();
        services.AddSingleton<IFileDialogService, FileDialogService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<IShellService, ShellService>();
        services.AddSingleton(_ => CreateHttpClient(TimeSpan.FromSeconds(20)));
        services.AddSingleton<IUpdateService, UpdateService>();
        services.AddSingleton<IUpdateInstaller>(sp => new UpdateInstaller(
            CreateHttpClient(TimeSpan.FromMinutes(10)), sp.GetRequiredService<ILogger<UpdateInstaller>>()));

        // Roblox
        services.AddSingleton<IFastFlagService, FastFlagService>();
        services.AddSingleton<IRobloxFontService, RobloxFontService>();
        services.AddSingleton<IRobloxModService, RobloxModService>();
        services.AddSingleton<IPlayHistoryService, PlayHistoryService>();
        services.AddSingleton<ITrayService, TrayService>();
        services.AddSingleton<ILastServerService, LastServerService>();
        services.AddSingleton<IServerRegionService, ServerRegionService>();
        services.AddSingleton<IGameJoinAlerts, GameJoinAlerts>();
        services.AddSingleton<ICrashHistory, CrashHistory>();
        services.AddSingleton<ICrashAlerts, CrashAlerts>();
        services.AddSingleton<IPlayReminder, PlayReminder>();
        services.AddSingleton<ISessionSummary, SessionSummary>();
        services.AddSingleton<IDailyLimit, DailyLimit>();
        services.AddSingleton<Services.Clips.IClipService, Services.Clips.ClipService>();
        services.AddSingleton<ISessionComforts, SessionComforts>();
        services.AddSingleton<IBackgroundMute, BackgroundMute>();
        services.AddSingleton<IGameSearchService, GameSearchService>();
        services.AddSingleton<ICardImageUploader>(_ => new CardImageUploader(CreateHttpClient(TimeSpan.FromMinutes(2))));
        services.AddSingleton<IRobloxProcessTuner, RobloxProcessTuner>();
        services.AddSingleton<Nexstrap.Services.Maintenance.ICleanupService, Nexstrap.Services.Maintenance.CleanupService>();
        services.AddSingleton(sp => new Nexstrap.Services.Maintenance.GlobalDowntimeService(
            new HttpClient { Timeout = TimeSpan.FromSeconds(6) }, sp.GetRequiredService<ILogger<Nexstrap.Services.Maintenance.GlobalDowntimeService>>()));
        services.AddSingleton<IWindowsStartup, WindowsStartup>();
        services.AddSingleton<IRobloxLocator, RobloxLocator>();
        services.AddSingleton<IRobloxLauncher, RobloxLauncher>();
        // Large downloads get their own client so the short API timeout doesn't cut them off.
        services.AddSingleton<IRobloxDeployment>(sp => new RobloxDeployment(
            CreateHttpClient(TimeSpan.FromMinutes(30)), sp.GetRequiredService<ILogger<RobloxDeployment>>()));
        services.AddSingleton<IRobloxClientService, RobloxClientService>();
        services.AddSingleton<IStudioService>(sp => new StudioService(
            RobloxDeployment.ForStudio(CreateHttpClient(TimeSpan.FromMinutes(30)), sp.GetRequiredService<ILogger<RobloxDeployment>>()),
            sp.GetRequiredService<ILogger<StudioService>>()));
        services.AddSingleton<StudioViewModel>();
        services.AddSingleton<IExperienceInfoService, ExperienceInfoService>();
        services.AddSingleton<IDisplayInfo, DisplayInfo>();
        services.AddSingleton<IRobloxSessionService, RobloxSessionService>();
        services.AddSingleton<IRobloxUserSettingsService, RobloxUserSettingsService>();
        services.AddSingleton<IProtocolRegistration, ProtocolRegistration>();

        // Discord & integrations
        services.AddSingleton<IDiscordIpcClient, DiscordIpcClient>();
        services.AddSingleton<IRichPresenceService, RichPresenceService>();
        services.AddSingleton<ICompanionAppService, CompanionAppService>();
        services.AddSingleton<INotificationCenter, NotificationCenter>();
        services.AddSingleton<ILaunchScreen, LaunchScreenService>();
        services.AddSingleton<IGameShortcutService, GameShortcutService>();
        services.AddSingleton<ILaunchCoordinator, LaunchCoordinator>();
        services.AddSingleton<IServerBrowserService, ServerBrowserService>();
        services.AddSingleton<PerformanceOverlayService>();
        services.AddSingleton<IConfigTransferService, ConfigTransferService>();
        services.AddSingleton<IInstallService, InstallService>();
        services.AddSingleton<SetupViewModel>();

        // Pages (singletons so state survives tab switches)
        services.AddSingleton<WelcomeViewModel>();
        services.AddSingleton<LegalViewModel>();
        services.AddSingleton<StatsViewModel>();
        services.AddSingleton<ScreenshotsViewModel>();
        services.AddSingleton<LogsViewModel>();
        services.AddSingleton<MoscowViewModel>();
        services.AddSingleton<IGameProfileService, GameProfileService>();
        services.AddSingleton<IHotkeyService, HotkeyService>();
        services.AddSingleton<IRobloxAutoUpdater, RobloxAutoUpdater>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<AppearanceViewModel>();
        services.AddSingleton<NotificationsViewModel>();
        services.AddSingleton<GamesViewModel>();
        services.AddSingleton<ServersViewModel>();
        services.AddSingleton<LaunchScreenViewModel>();
        services.AddSingleton<PerformanceViewModel>();
        services.AddSingleton<FastFlagsViewModel>();
        services.AddSingleton<RobloxSettingsViewModel>();
        services.AddSingleton<IntegrationsViewModel>();
        services.AddSingleton<AboutViewModel>();

        // Shell
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue(AppInfo.Name, AppInfo.VersionString));
        return client;
    }

    private void HookGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            _logger?.LogCritical(args.ExceptionObject as Exception, "Unhandled exception (terminating: {Terminating})", args.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.LogError(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unhandled UI exception");
        e.Handled = true;

        // Keep the app alive and tell the user what happened instead of silently crashing.
        try
        {
            _services?.GetService<IDialogService>()?.Show(
                Loc.Get("App.SomethingWentWrong"),
                Loc.Get("App.NexstrapHitAnUnexpectedErrorYour"),
                DialogKind.Error,
                e.Exception.ToString());
        }
        catch (Exception dialogError)
        {
            _logger?.LogCritical(dialogError, "Could not show the error dialog");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _logger?.LogInformation("Exiting with code {Code}", e.ApplicationExitCode);
        _services?.GetService<ISettingsService>()?.Save();
        _services?.GetService<IPlayHistoryService>()?.Flush();
        _services?.Dispose();
        _showRequests?.Dispose();
        base.OnExit(e);
    }
}
