using System.IO;
using System.Windows;
using ClipboardAccessControl.App;
using Forms = System.Windows.Forms;

namespace ClipboardAccessControl.App.Services;

internal sealed class TrayIconService : IDisposable
{
    private readonly Window _mainWindow;
    private readonly HookHostManager _hookHostManager;
    private readonly AppSettings _settings;
    private readonly AppLog _log;
    private readonly Action _exit;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _visibilityItem;
    private readonly Forms.ToolStripMenuItem _toggleHookItem;
    private SettingsWindow? _settingsWindow;
    private bool _disposed;
    private bool _operationInProgress;

    public TrayIconService(Window mainWindow, HookHostManager hookHostManager, AppSettings settings, AppLog log, Action exit)
    {
        _mainWindow = mainWindow;
        _hookHostManager = hookHostManager;
        _settings = settings;
        _log = log;
        _exit = exit;

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
        _toggleHookItem = new Forms.ToolStripMenuItem("停止注入", null, (_, _) => ToggleHook());
        _visibilityItem = new Forms.ToolStripMenuItem("隐藏窗口", null, (_, _) => ToggleMainWindowVisibility());
        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, _) => UpdateVisibilityItem();
        menu.Items.Add(_visibilityItem);
        menu.Items.Add(new Forms.ToolStripMenuItem("设置", null, (_, _) => ShowSettingsWindow()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_toggleHookItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("退出", null, (_, _) => _exit()));

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = File.Exists(iconPath) ? new System.Drawing.Icon(iconPath) : System.Drawing.SystemIcons.Application,
            Text = "剪贴板访问审批",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();
        _hookHostManager.StateChanged += HookHostManager_StateChanged;
        UpdateHookState();
    }

    private void HookHostManager_StateChanged(object? sender, EventArgs e)
    {
        _mainWindow.Dispatcher.BeginInvoke(UpdateHookState);
    }

    private async void ToggleHook()
    {
        if (_operationInProgress)
        {
            return;
        }

        if (_hookHostManager.IsRunning)
        {
            await StopHookWithProgressAsync();
        }
        else
        {
            _operationInProgress = true;
            _toggleHookItem.Enabled = false;
            try
            {
                _hookHostManager.Start();
            }
            finally
            {
                _operationInProgress = false;
                _toggleHookItem.Enabled = true;
            }
        }

        UpdateHookState();
    }

    private void UpdateHookState()
    {
        _toggleHookItem.Text = _hookHostManager.IsRunning ? "停止注入" : "开始注入";
    }

    private void UpdateVisibilityItem()
    {
        _visibilityItem.Text = _mainWindow.IsVisible ? "隐藏窗口" : "显示窗口";
    }

    private void ToggleMainWindowVisibility()
    {
        if (_mainWindow.IsVisible)
        {
            _mainWindow.Hide();
            return;
        }

        ShowMainWindow();
    }

    private async Task StopHookWithProgressAsync()
    {
        _operationInProgress = true;
        _toggleHookItem.Enabled = false;
        await _mainWindow.Dispatcher.InvokeAsync(() =>
        {
            if (!_mainWindow.IsVisible)
            {
                _mainWindow.Show();
            }
        });

        try
        {
            await HookStopHelper.StopWithProgressAsync(_hookHostManager, _log, _mainWindow);
        }
        finally
        {
            _operationInProgress = false;
            _toggleHookItem.Enabled = true;
            UpdateHookState();
        }
    }

    private void ShowMainWindow()
    {
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    private void ShowSettingsWindow()
    {
        _mainWindow.Dispatcher.BeginInvoke(() =>
        {
            if (_settingsWindow is { IsVisible: true })
            {
                _settingsWindow.Activate();
                return;
            }

            _settingsWindow = new SettingsWindow(_settings);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hookHostManager.StateChanged -= HookHostManager_StateChanged;
        _settingsWindow?.Close();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}
