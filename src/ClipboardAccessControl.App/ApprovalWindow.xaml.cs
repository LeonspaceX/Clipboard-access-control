using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ClipboardAccessControl.App.Protocol;
using ClipboardAccessControl.App.Services;

namespace ClipboardAccessControl.App;

public partial class ApprovalWindow : Window
{
    private const int AutoDenySeconds = 10;
    private readonly DispatcherTimer _autoDenyTimer;
    private int _remainingSeconds = AutoDenySeconds;
    private bool _closeAnimationCompleted;
    private bool _closeAnimationStarted;

    public ClipboardDecision Decision { get; internal set; } = ClipboardDecision.Deny;
    public bool WasExplicitlyAllowed { get; private set; }
    public bool WasExplicitlyDenied { get; private set; }
    public bool RememberChoice => RememberChoiceCheckBox.IsChecked == true && RememberChoiceCheckBox.Visibility == Visibility.Visible;

    public ApprovalWindow(ProcessIdentity process, bool showRememberChoice)
    {
        InitializeComponent();
        ProcessNameText.Text = process.DisplayName;
        PathText.Text = process.Path;
        ProcessIconImage.Source = ProcessIconProvider.TryGetIcon(process.Path);
        RememberChoiceCheckBox.Visibility = showRememberChoice ? Visibility.Visible : Visibility.Collapsed;

        _autoDenyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoDenyTimer.Tick += AutoDenyTimer_Tick;
        Closed += (_, _) => _autoDenyTimer.Stop();
        Closing += ApprovalWindow_Closing;
        Loaded += ApprovalWindow_Loaded;
        UpdateDenyButtonText();
        _autoDenyTimer.Start();
    }

    private void ApprovalWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (FindResource("PopupInStoryboard") is Storyboard storyboard)
        {
            storyboard.Begin(this);
        }
    }

    private void ApprovalWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closeAnimationCompleted)
        {
            return;
        }

        e.Cancel = true;
        if (_closeAnimationStarted)
        {
            return;
        }

        _closeAnimationStarted = true;
        _autoDenyTimer.Stop();
        if (FindResource("PopupOutStoryboard") is not Storyboard storyboard)
        {
            _closeAnimationCompleted = true;
            Close();
            return;
        }

        storyboard.Completed += (_, _) =>
        {
            _closeAnimationCompleted = true;
            Close();
        };
        storyboard.Begin(this);
    }

    private void AutoDenyTimer_Tick(object? sender, EventArgs e)
    {
        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            _autoDenyTimer.Stop();
            Close();
            return;
        }

        UpdateDenyButtonText();
    }

    private void UpdateDenyButtonText()
    {
        DenyButton.Content = $"拒绝 ({_remainingSeconds})";
    }

    private void AllowButton_Click(object sender, RoutedEventArgs e)
    {
        Allow();
    }

    private void DenyButton_Click(object sender, RoutedEventArgs e)
    {
        Deny(explicitDeny: true);
    }

    private void ApprovalWindow_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Allow();
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Deny(explicitDeny: true);
        }
    }

    private void Allow()
    {
        _autoDenyTimer.Stop();
        Decision = ClipboardDecision.Allow;
        WasExplicitlyAllowed = true;
        Close();
    }

    private void Deny(bool explicitDeny)
    {
        _autoDenyTimer.Stop();
        Decision = ClipboardDecision.Deny;
        WasExplicitlyDenied = explicitDeny;
        Close();
    }
}
