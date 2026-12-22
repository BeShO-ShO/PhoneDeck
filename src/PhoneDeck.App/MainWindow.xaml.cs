using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PhoneDeck.App.Services;
using PhoneDeck.App.Viewer;
using PhoneDeck.App.Views;
using PhoneDeck.Core;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace PhoneDeck.App;

public partial class MainWindow : FluentWindow
{
    private bool _warnedAboutTray;

    // Created once and kept, so each page keeps its state and its subscriptions are made once.
    private readonly HomePage _home = new();
    private readonly StatusPage _details = new();
    private readonly SettingsPage _settings = new();

    public MainWindow()
    {
        InitializeComponent();
        // Applies the Mica backdrop and keeps tracking light/dark changes made while running.
        SystemThemeWatcher.Watch(this);
        Loaded += (_, _) =>
        {
            ShowHome();
            KeepReachable();
        };
        // Again once shown: moving to a screen with another scale can still resize it.
        ContentRendered += (_, _) => KeepReachable();
    }

    /// <summary>
    /// Moves the window back if its title bar is off the screen. WPF centres a new window with the
    /// main screen's scale, so on a 100% screen beside a 150% one it opened 54 pixels too high.
    /// </summary>
    public void KeepReachable()
    {
        if (WindowState != WindowState.Normal) return;
        var window = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (window == IntPtr.Zero || !ViewerNative.GetWindowRect(window, out var rect)) return;
        var work = ViewerNative.MonitorInfo(ViewerNative.MonitorFromWindow(window, 2)).rcWork;
        if (new WindowPlacement(rect.Left, rect.Top, rect.Width, rect.Height)
                .BroughtInto(new WindowPlacement(work.Left, work.Top, work.Width, work.Height)) is not { } to) return;
        ViewerNative.SetWindowPos(window, IntPtr.Zero, to.Left, to.Top, to.Width, to.Height,
            ViewerNative.SWP_NOZORDER | ViewerNative.SWP_NOACTIVATE);
    }

    public void ShowHome() => Show(_home, "Home");

    public void ShowDetails() => Show(_details, "Details");

    public void ShowSettings() => Show(_settings, "Settings");

    /// <summary>
    /// A short fade and slide of the contents, so the window doesn't pop up when it returns from the
    /// tray. Follows Windows' "Animation effects" setting.
    /// </summary>
    public void AnimateIn()
    {
        if (!SystemParameters.ClientAreaAnimation || Content is not FrameworkElement content) return;

        // Stop: afterwards the contents are exactly as they were before.
        DoubleAnimation Run(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        var slide = new TranslateTransform();
        content.RenderTransform = slide;
        content.BeginAnimation(OpacityProperty, Run(0, 1));
        slide.BeginAnimation(TranslateTransform.YProperty, Run(16, 0));
    }

    private void Show(Page page, string title)
    {
        PageHost.Content = page;
        PageTitle.Text = title;
        var home = page == _home;
        BackButton.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        DetailsButton.Visibility = page == _details ? Visibility.Collapsed : Visibility.Visible;
        SettingsButton.Visibility = page == _settings ? Visibility.Collapsed : Visibility.Visible;
    }

    // Dragging past the end otherwise makes Windows bounce the whole window.
    private void OnBoundaryFeedback(object? sender, System.Windows.Input.ManipulationBoundaryFeedbackEventArgs e) =>
        e.Handled = true;

    private void OnBack(object sender, RoutedEventArgs e) => ShowHome();

    private void OnDetails(object sender, RoutedEventArgs e) => ShowDetails();

    private void OnSettings(object sender, RoutedEventArgs e) => ShowSettings();

    // Staying resident keeps the GATT attribute table alive, which is what hosts reconnect to.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (App.Current.IsExiting)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;

        if (!AppSettings.Instance.CloseToTray)
        {
            App.Current.ExitApplication();
            return;
        }

        Hide();
        if (_warnedAboutTray) return;
        _warnedAboutTray = true;
        App.Current.Tray?.ShowMessage("Still running. Right-click the tray icon to exit.");
    }
}
