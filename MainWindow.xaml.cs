using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HardwareMonitor.ViewModels;

namespace HardwareMonitor;

public partial class MainWindow : Window
{
  private readonly MainViewModel _viewModel = new();

  public MainWindow()
  {
    InitializeComponent();
    DataContext = _viewModel;
    Loaded += (_, _) => _viewModel.Start(Dispatcher);
    Closed += (_, _) => _viewModel.Dispose();
  }

  private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (e.ChangedButton != MouseButton.Left)
      return;

    if (IsInsideButton(e.OriginalSource as DependencyObject))
      return;

    DragMove();
  }

  private void MenuButton_Click(object sender, RoutedEventArgs e)
  {
    _viewModel.ToggleDropdownMenu();
  }

  private void AboutMenuButton_Click(object sender, RoutedEventArgs e)
  {
    _viewModel.OpenAboutSection();
  }

  private void RepoLinkButton_Click(object sender, RoutedEventArgs e)
  {
    try
    {
      Process.Start(new ProcessStartInfo(_viewModel.RepositoryUrl)
      {
        UseShellExecute = true
      });
    }
    catch
    {
      // Ignore if no default browser is registered.
    }
  }

  private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
  {
    await _viewModel.CheckForUpdatesManualAsync(Dispatcher);
  }

  private async void ConfirmUpdateButton_Click(object sender, RoutedEventArgs e)
  {
    await _viewModel.ConfirmAndInstallUpdateAsync(Dispatcher);
  }

  private void DismissUpdateButton_Click(object sender, RoutedEventArgs e)
  {
    _viewModel.DismissUpdateBanner();
  }

  private void CancelDownloadButton_Click(object sender, RoutedEventArgs e)
  {
    _viewModel.CancelDownload();
  }

  private void PinButton_Click(object sender, RoutedEventArgs e)
  {
    _viewModel.IsPinned = !_viewModel.IsPinned;
  }

  private void MinimizeButton_Click(object sender, RoutedEventArgs e)
  {
    WindowState = WindowState.Minimized;
  }

  private void CloseButton_Click(object sender, RoutedEventArgs e)
  {
    Close();
  }

  private static bool IsInsideButton(DependencyObject? source)
  {
    while (source is not null)
    {
      if (source is Button)
        return true;

      source = VisualTreeHelper.GetParent(source);
    }

    return false;
  }
}
