using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PhoneDeck.App.Services;
using PhoneDeck.App.Views;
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
        Loaded += (_, _) => ShowHome();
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
