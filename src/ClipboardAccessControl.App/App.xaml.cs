using System.Windows;
using ClipboardAccessControl.App.Services;

namespace ClipboardAccessControl.App;

public partial class App : System.Windows.Application
{
    private readonly AppLog _log = new();
    private readonly AppSettings _settings = new();
    private ClipboardPipeServer? _pipeServer;
    private HookHostManager? _hookHostManager;
    private TrayIconService? _trayIcon;

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
            _log.Error($"UI 未处理异常: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            _log.Error($"未处理异常: {e.ExceptionObject}");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _settings.Load();

        var displayNameProvider = new ProcessDisplayNameProvider(_settings);
        var approvalCoordinator = new ApprovalCoordinator(_log, displayNameProvider, _settings);
        _pipeServer = new ClipboardPipeServer(approvalCoordinator, _log);
        _hookHostManager = new HookHostManager(_log);

        var mainWindow = new MainWindow(_log, _hookHostManager);
        MainWindow = mainWindow;
        mainWindow.Show();
        _trayIcon = new TrayIconService(mainWindow, _hookHostManager, _settings, _log, () => mainWindow.RequestExit());

        _pipeServer.Start();
        _hookHostManager.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _hookHostManager?.Dispose();
        _pipeServer?.Dispose();
        base.OnExit(e);
    }
}
