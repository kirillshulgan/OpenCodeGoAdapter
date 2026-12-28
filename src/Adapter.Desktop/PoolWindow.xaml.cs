using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using OpenCodeGoAdapter.Configuration;

namespace Adapter.Desktop;

public partial class PoolWindow : Window
{
    private readonly PoolViewModel _model;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CancellationTokenSource? _refresh;
    private PoolAction? _editing;
    private bool _binding;
    internal Func<string, bool> ConfirmPrompt { get; set; }

    internal PoolWindow(PoolViewModel model)
    {
        InitializeComponent();
        _model = model;
        DataContext = model;
        ConfirmPrompt = text => MessageBox.Show(this, text, Title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        BindChoices();
        _model.Refresh();
        _timer.Tick += Tick;
        _timer.Start();
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (!_model.Busy && _editing == null) _model.Refresh();
    }

    private void BindChoices()
    {
        _binding = true;
        Picker.ItemsSource = _model.Choices;
        Picker.SelectedIndex = _model.Position;
        Pager.Visibility = _model.HasPrevious || _model.HasNext ? Visibility.Visible : Visibility.Collapsed;
        _binding = false;
    }

    private void SelectKey(object sender, SelectionChangedEventArgs e)
    {
        if (!_binding && Picker.SelectedIndex >= 0 && !_model.Busy) _model.Select(Picker.SelectedIndex);
    }

    private void Previous(object sender, RoutedEventArgs e) { _model.Page(-1); BindChoices(); }
    private void Next(object sender, RoutedEventArgs e) { _model.Page(1); BindChoices(); }

    private async void Change(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PoolAction action } &&
            await _model.ChangeAsync(action, ConfirmPrompt)) BindChoices();
    }

    private void BeginEdit(object sender, RoutedEventArgs e)
    {
        if (sender is not ContentControl { Tag: PoolAction action } button) return;
        _editing = action;
        _model.Notice = _model.Error = "";
        Caption.Text = button.Content.ToString();
        AliasBox.Text = action == PoolAction.Add ? "" : _model.Alias;
        Secret.Clear();
        SecretPanel.Visibility = action == PoolAction.Rename ? Visibility.Collapsed : Visibility.Visible;
        Dashboard.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Scroll.ScrollToTop();
        AliasBox.Focus();
    }

    private void EndEdit()
    {
        Secret.Clear();
        AliasBox.Clear();
        _editing = null;
        Editor.Visibility = Visibility.Collapsed;
        Dashboard.Visibility = Visibility.Visible;
        Picker.Focus();
    }

    private async void Save(object sender, RoutedEventArgs e)
    {
        if (_editing is not { } action || _model.Busy) return;
        if (!await _model.ChangeAsync(action, ConfirmPrompt, AliasBox.Text,
                action == PoolAction.Rename ? null : Secret.Password)) return;
        BindChoices();
        EndEdit();
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        _model.Error = "";
        EndEdit();
    }

    private async void RefreshQuota(object sender, RoutedEventArgs e)
    {
        if (_model.Busy) return;
        using var cancel = new CancellationTokenSource();
        _refresh = cancel;
        try { await _model.RefreshGoAsync(cancel.Token); }
        finally
        {
            _refresh = null;
            if (cancel.IsCancellationRequested) Close();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !e.Handled)
        {
            e.Handled = true;
            if (_editing == null) Close();
            else if (!_model.Busy) Cancel(this, e);
        }
        base.OnKeyDown(e);
    }

    private void ClosePool(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_model.Busy)
        {
            e.Cancel = true;
            _refresh?.Cancel();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _timer.Tick -= Tick;
        Secret.Clear();
        base.OnClosed(e);
    }
}
