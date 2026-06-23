using System.Collections.Specialized;
using System.Text;
using System.Windows;
using ClipboardAccessControl.App.Services;
using Wpf.Ui.Controls;

namespace ClipboardAccessControl.App;

public partial class MainWindow : FluentWindow
{
    private readonly HookHostManager _hookHostManager;
    private readonly AppLog _log;
    private bool _isClosing;
    private bool _allowClose;
    private bool _forceClose;
    private bool _operationInProgress;

    public MainWindow(AppLog log, HookHostManager hookHostManager)
    {
        InitializeComponent();
        _log = log;
        _hookHostManager = hookHostManager;
        _log.Entries.CollectionChanged += LogEntries_CollectionChanged;
        _hookHostManager.StateChanged += (_, _) => Dispatcher.BeginInvoke(UpdateHookState);
        Closing += MainWindow_Closing;
        RefreshLogText();
        UpdateHookState();
    }

    public void RequestExit()
    {
        _forceClose = true;
        Close();
    }

    private void LogEntries_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshLogText();
    }

    private void RefreshLogText()
    {
        var builder = new StringBuilder();
        foreach (var entry in _log.Entries)
        {
            builder.AppendLine(entry);
        }

        var hadFocus = LogTextBox.IsKeyboardFocusWithin;
        var caret = LogTextBox.CaretIndex;
        LogTextBox.Text = builder.ToString();
        if (hadFocus)
        {
            LogTextBox.CaretIndex = Math.Min(caret, LogTextBox.Text.Length);
        }
        else
        {
            LogTextBox.ScrollToEnd();
        }
    }

    private async void ToggleHookButton_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
        {
            return;
        }

        if (_hookHostManager.IsRunning)
        {
            await StopHookWithProgressAsync(owner: this);
        }
        else
        {
            _operationInProgress = true;
            ToggleHookButton.IsEnabled = false;
            try
            {
                _hookHostManager.Start();
            }
            finally
            {
                _operationInProgress = false;
                ToggleHookButton.IsEnabled = true;
            }
        }

        UpdateHookState();
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        RequestExit();
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            _log.Entries.CollectionChanged -= LogEntries_CollectionChanged;
            return;
        }

        if (!_forceClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        e.Cancel = true;
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        ToggleHookButton.IsEnabled = false;
        try
        {
            if (_hookHostManager.IsRunning)
            {
                await StopHookWithProgressAsync(owner: null);
            }
        }
        catch (Exception ex)
        {
            _log.Error($"退出时停止注入失败: {ex.Message}");
        }
        finally
        {
            _allowClose = true;
            Closing -= MainWindow_Closing;
            _log.Entries.CollectionChanged -= LogEntries_CollectionChanged;
            await Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    Close();
                }
                catch (InvalidOperationException ex)
                {
                    _log.Warn($"关闭主窗口失败，改为退出应用: {ex.Message}");
                    System.Windows.Application.Current.Shutdown();
                }
            }, System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void UpdateHookState()
    {
        ToggleHookButton.Content = _hookHostManager.IsRunning ? "停止注入" : "开始注入";
    }

    private async Task StopHookWithProgressAsync(Window? owner)
    {
        _operationInProgress = true;
        ToggleHookButton.IsEnabled = false;
        try
        {
            await HookStopHelper.StopWithProgressAsync(_hookHostManager, _log, owner);
        }
        finally
        {
            _operationInProgress = false;
            if (!_allowClose)
            {
                ToggleHookButton.IsEnabled = true;
                UpdateHookState();
            }
        }
    }
}
