using System.Windows;
using ClipboardAccessControl.App.Services;
using Wpf.Ui;
using Wpf.Ui.Controls;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfComboBoxItem = System.Windows.Controls.ComboBoxItem;

namespace ClipboardAccessControl.App;

public partial class SettingsWindow : FluentWindow
{
    private readonly AppSettings _settings;
    private readonly SnackbarService _snackbarService = new();
    private readonly AppThemeMode _originalThemeMode;
    private bool _isInitializing;
    private bool _saved;

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _originalThemeMode = _settings.ThemeMode;
        _isInitializing = true;
        SelectItemByTag(DisplayModeComboBox, _settings.ProcessDisplayMode.ToString());
        SelectItemByTag(ThemeModeComboBox, _settings.ThemeMode.ToString());
        AutoAllowToggle.IsChecked = _settings.AutoAllowOnUnchangedClipboard;
        RefreshRuleLists();
        _isInitializing = false;
        _snackbarService.SetSnackbarPresenter(SnackbarPresenter);
        _snackbarService.DefaultTimeOut = TimeSpan.FromSeconds(2);
        Closed += SettingsWindow_Closed;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (TryGetSelectedTag(DisplayModeComboBox, out var displayMode) &&
            Enum.TryParse<ProcessDisplayMode>(displayMode, out var parsedDisplayMode))
        {
            _settings.ProcessDisplayMode = parsedDisplayMode;
        }

        if (TryGetSelectedTag(ThemeModeComboBox, out var themeMode) &&
            Enum.TryParse<AppThemeMode>(themeMode, out var parsedThemeMode))
        {
            _settings.ThemeMode = parsedThemeMode;
        }

        _settings.AutoAllowOnUnchangedClipboard = AutoAllowToggle.IsChecked == true;

        _settings.Save();
        _saved = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ClearRememberedChoicesButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.ClearRememberedChoices();
        _snackbarService.Show("清除成功", string.Empty, ControlAppearance.Secondary, null, TimeSpan.FromSeconds(2));
    }

    private void AddWhiteListButton_Click(object sender, RoutedEventArgs e)
    {
        var path = GetRulePath();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _settings.AddWhiteListPath(path);
        RefreshRuleLists();
    }

    private void AddBlackListButton_Click(object sender, RoutedEventArgs e)
    {
        var path = GetRulePath();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _settings.AddBlackListPath(path);
        RefreshRuleLists();
    }

    private void RemoveWhiteListButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var path in WhiteListBox.SelectedItems.OfType<string>().ToArray())
        {
            _settings.RemoveWhiteListPath(path);
        }

        RefreshRuleLists();
    }

    private void RemoveBlackListButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var path in BlackListBox.SelectedItems.OfType<string>().ToArray())
        {
            _settings.RemoveBlackListPath(path);
        }

        RefreshRuleLists();
    }

    private void ThemeModeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        if (TryGetSelectedTag(ThemeModeComboBox, out var themeMode) &&
            Enum.TryParse<AppThemeMode>(themeMode, out var parsedThemeMode))
        {
            AppSettings.ApplyTheme(parsedThemeMode);
        }
    }

    private void SettingsWindow_Closed(object? sender, EventArgs e)
    {
        if (!_saved)
        {
            AppSettings.ApplyTheme(_originalThemeMode);
        }
    }

    private void RefreshRuleLists()
    {
        WhiteListBox.ItemsSource = null;
        WhiteListBox.ItemsSource = _settings.WhiteListPaths.ToArray();
        BlackListBox.ItemsSource = null;
        BlackListBox.ItemsSource = _settings.BlackListPaths.ToArray();
        RulePathComboBox.ItemsSource = null;
        RulePathComboBox.ItemsSource = _settings.KnownPaths.ToArray();
    }

    private string GetRulePath()
    {
        return RulePathComboBox.Text.Trim();
    }

    private static void SelectItemByTag(WpfComboBox comboBox, string tag)
    {
        foreach (var item in comboBox.Items.OfType<WpfComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }

        comboBox.SelectedIndex = 0;
    }

    private static bool TryGetSelectedTag(WpfComboBox comboBox, out string tag)
    {
        tag = string.Empty;
        if (comboBox.SelectedItem is not WpfComboBoxItem item || item.Tag is null)
        {
            return false;
        }

        tag = item.Tag.ToString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(tag);
    }
}
