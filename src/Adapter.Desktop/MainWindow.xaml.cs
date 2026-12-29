using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wpf.Ui.Controls;

namespace Adapter.Desktop;

public partial class MainWindow : Window
{
    private readonly DesktopViewModel _model;
    private TrayIcon? _tray;
    private WindowState _restoreState = WindowState.Normal;
    private bool _exitRequested;
    private bool _sessionEnding;
    private bool _closing;
    private bool _finished;

    public MainWindow(DesktopViewModel model)
    {
        InitializeComponent();
        _model = model;
        model.HostSettings.ClearDeviceField = HostPanel.Device.Clear;
        DataContext = model;
        model.PropertyChanged += ModelChanged;
        MinWidth = Math.Min(MinWidth, SystemParameters.WorkArea.Width);
        MinHeight = Math.Min(MinHeight, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        UpdateSelections();
        model.Confirm = text => System.Windows.MessageBox.Show(this, text, Title, System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.No) ==
            System.Windows.MessageBoxResult.Yes;
        model.WriteClipboard = System.Windows.Clipboard.SetText;
        model.ShowPool = pool => new PoolWindow(pool) { Owner = this }.ShowDialog();
        model.ShowModels = models => new ModelsWindow(models) { Owner = this }.ShowDialog();
        model.ShowEditor = (old, save) => new ProfileWindow(model, old, save) { Owner = this }.ShowDialog() == true;
        model.ShowPrimaryEditor = (endpoint, save) =>
            new ProfileWindow(model, endpoint, save) { Owner = this }.ShowDialog() == true;
        SizeChanged += (_, _) =>
        {
            var compact = ActualWidth < 880;
            System.Windows.Controls.DockPanel.SetDock(Controls,
                compact ? System.Windows.Controls.Dock.Top : System.Windows.Controls.Dock.Right);
            PageHeading.Margin = new Thickness(0, compact ? 10 : 0, 0, 0);
        };
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DesktopViewModel.Running))
        {
            StatusBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
                _model.Running ? "StatusBrush" : "EdgeBrush");
            StateLabel.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
                _model.Running ? "AccentInk" : "InkBrush");
        }
        if (e.PropertyName == nameof(DesktopViewModel.Page))
        {
            Visibility Shown(DesktopPage page) => _model.Page == (int)page ? Visibility.Visible : Visibility.Collapsed;
            OverviewPage.Visibility = Shown(DesktopPage.Overview);
            ProfilesPage.Visibility = Shown(DesktopPage.Profiles);
            ActivityPage.Visibility = Shown(DesktopPage.Activity);
            SettingsPage.Visibility = Shown(DesktopPage.Settings);
            HistoryPage.Visibility = Shown(DesktopPage.History);
            StatisticsPage.Visibility = Shown(DesktopPage.Statistics);
            Scroll.ScrollToTop();
        }
        if (e.PropertyName is nameof(DesktopViewModel.Dark) or nameof(DesktopViewModel.English)) UpdateSelections();
    }

    private void UpdateSelections()
    {
        English.Appearance = _model.English ? ControlAppearance.Primary : ControlAppearance.Secondary;
        Russian.Appearance = !_model.English ? ControlAppearance.Primary : ControlAppearance.Secondary;
        Dark.Appearance = _model.Dark ? ControlAppearance.Primary : ControlAppearance.Secondary;
        Light.Appearance = !_model.Dark ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void OpenActivity(object sender, RoutedEventArgs e) => _model.Page = (int)DesktopPage.Activity;

    internal async Task StartAsync(bool automatic, TrayIcon.Notify? notify = null, TrayIcon.Track? track = null)
    {
        // The setup presenter shows the owner if credentials are needed before initialization completes.
        if (!automatic) Show();
        await _model.InitializeAsync();
        if (_closing) return;
        if (_model.SetupCancelled)
        {
            ExitApplication();
            return;
        }
        if (!IsVisible)
        {
            if (automatic && _model.StartInTray && _model.Running && _model.Error == null &&
                _model.PreferenceError == null && !_model.ProfilesUnreadable)
            {
                // Register against a real HWND without flashing the window. EnsureTray restores it on failure.
                new WindowInteropHelper(this).EnsureHandle();
                _model.SetTrayHidden(true);
            }
            else Show();
        }
        EnableTray(notify, track);
    }

    internal void EnableTray(TrayIcon.Notify? notify = null, TrayIcon.Track? track = null)
    {
        if (_closing || _tray != null) return;
        _tray = new TrayIcon(this, _model, notify, track);
        TrayButton.Visibility = Visibility.Visible;
        if (EnsureTray() && WindowState == WindowState.Minimized && _model.MinimizeToTray)
            HideInTray();
    }

    internal bool EnsureTray()
    {
        if (_closing || _tray == null) return false;
        var available = _tray.EnsureRegistered();
        TrayError.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        if (!available && !IsVisible) RestoreFromTray();
        return available;
    }

    private void HideToTray(object sender, RoutedEventArgs e)
    {
        if (_model.CanHideToTray) HideInTray();
    }

    private void HideInTray()
    {
        if (_closing || !IsVisible || !EnsureTray()) return;
        _model.SetTrayHidden(true);
        Hide();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Minimized)
        {
            _restoreState = WindowState;
            return;
        }
        if (_tray == null || !_model.MinimizeToTray || _closing) return;
        // Complete the native minimize transition before hiding the HWND.
        Dispatcher.InvokeAsync(() =>
        {
            if (WindowState == WindowState.Minimized && _model.MinimizeToTray) HideInTray();
        });
    }

    internal void RestoreFromTray()
    {
        if (_closing) return;
        var target = WindowState == WindowState.Minimized ? _restoreState : WindowState;
        var hidden = !IsVisible;
        if (hidden)
        {
            // WPF rejects Show() with ShowActivated=false and WindowState=Maximized.
            if (!ShowActivated && WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            Show();
        }
        // Changing WindowState on a hidden minimized HWND may only update WPF's property.
        if (WindowState != target) WindowState = target;
        if (hidden) _model.SetTrayHidden(false);
        if (ShowActivated) Activate();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is >= Key.D1 and <= Key.D6)
        {
            _model.Page = e.Key - Key.D1;
            Navigation.Focus();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    internal void ExitApplication()
    {
        if (_closing) return;
        _exitRequested = true;
        Close();
    }

    internal void PrepareForSessionEnd()
    {
        // WPF may ignore Closing cancellation during logoff. Remove the icon synchronously.
        _sessionEnding = true;
        BeginShutdown();
    }

    private void BeginShutdown()
    {
        if (_closing) return;
        _closing = true;
        _tray?.Dispose();
        _tray = null;
        IsEnabled = false;
        _model.PropertyChanged -= ModelChanged;
        _model.BeginShutdown();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_finished || _sessionEnding) return;
        e.Cancel = true;
        if (_closing) return;
        if (!_exitRequested && _tray != null && _model.CloseToTray)
        {
            // Hide only after WPF has cancelled the close. A failed registration leaves the window reachable.
            await Dispatcher.InvokeAsync(HideInTray);
            return;
        }
        BeginShutdown();
        await System.Windows.Threading.Dispatcher.Yield();
        await _model.CloseAsync();
        if (_sessionEnding) return;
        _finished = true;
        Close();
    }

    internal bool HasRenderedSeries()
    {
        var width = (int)Chart.ActualWidth;
        var height = (int)Chart.ActualHeight;
        if (width <= 0 || height <= 0) return false;
        var frame = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        frame.Render(Chart);
        var pixels = new byte[width * height * 4];
        frame.CopyPixels(pixels, width * 4, 0);
        var count = 0;
        for (var i = 0; i < pixels.Length; i += 4)
            if (pixels[i] == 120 && pixels[i + 1] == 130 && pixels[i + 2] == 0 && ++count > 500)
                return true;
        return false;
    }
}
