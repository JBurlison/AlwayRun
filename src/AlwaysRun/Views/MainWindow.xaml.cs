using System.ComponentModel;
using System.Windows;
using AlwaysRun.ViewModels;

namespace AlwaysRun.Views;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _forceClose;
    private bool _shutdownStarted;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.ShowAddEditDialogRequested += OnShowAddEditDialogRequested;
        _viewModel.ShowHistoryDialogRequested += OnShowHistoryDialogRequested;
        _viewModel.ShowWebUiSettingsDialogRequested += OnShowWebUiSettingsDialogRequested;

        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
    }

    private void OnShowAddEditDialogRequested(object? sender, AddEditAppViewModel vm)
    {
        var dialog = new AddEditDialog(vm)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnShowHistoryDialogRequested(object? sender, HistoryViewModel vm)
    {
        var dialog = new HistoryDialog(vm)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnShowWebUiSettingsDialogRequested(object? sender, WebUiSettingsViewModel vm)
    {
        var dialog = new WebUiSettingsDialog(vm)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.ShowAddEditDialogRequested -= OnShowAddEditDialogRequested;
        _viewModel.ShowHistoryDialogRequested -= OnShowHistoryDialogRequested;
        _viewModel.ShowWebUiSettingsDialogRequested -= OnShowWebUiSettingsDialogRequested;
        base.OnClosed(e);
    }

    private async void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_forceClose)
        {
            // Allow close during shutdown
            return;
        }

        // Keep the window until shutdown has finished stopping the apps.
        e.Cancel = true;

        if (_shutdownStarted)
        {
            return;
        }

        if (!_viewModel.ExitOnClose)
        {
            // Minimize to tray instead of closing
            Hide();
            return;
        }

        // Exit on close is enabled - perform shutdown. Leave this handler first:
        // stopping the apps can finish synchronously, and Close() throws if it is
        // called while the window is still closing.
        await Task.Yield();
        try
        {
            await ForceCloseAsync();
        }
        finally
        {
            // ShutdownMode is OnExplicitShutdown, so we must always shut down the
            // application even if stopping apps threw an exception.
            System.Windows.Application.Current.Shutdown();
        }
    }

    /// <summary>
    /// Marks the window as shutting down so Windows session termination can close it
    /// cleanly without minimizing to the tray.
    /// </summary>
    public void MarkShuttingDown()
    {
        _shutdownStarted = true;
        _forceClose = true;
    }

    /// <summary>
    /// Forces the window to close (for application shutdown).
    /// </summary>
    public async Task ForceCloseAsync()
    {
        if (_shutdownStarted)
        {
            return;
        }

        _shutdownStarted = true;
        try
        {
            await _viewModel.ShutdownAsync();
        }
        finally
        {
            _forceClose = true;
            Close();
        }
    }

    /// <summary>
    /// Shows the window and brings it to the foreground.
    /// </summary>
    public void BringToForeground()
    {
        if (_shutdownStarted)
        {
            // A closed window cannot be shown again.
            return;
        }

        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }
}
