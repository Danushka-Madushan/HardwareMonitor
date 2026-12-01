using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HardwareMonitor.Services;
using HardwareMonitor.ViewModels;

namespace HardwareMonitor;

public partial class MainWindow : Window
{
  private const double NormalModeWidth = 340.0;
  private readonly MainViewModel _viewModel = new();

  public MainWindow()
  {
    InitializeComponent();
    DataContext = _viewModel;
    ApplyWindowModeSizing(clampToScreen: false);
    _viewModel.PropertyChanged += ViewModel_PropertyChanged;
    StateChanged += (_, _) => _viewModel.SetPollingPaused(WindowState == WindowState.Minimized);
    Loaded += (_, _) =>
    {
      ClampToWorkArea();
      _viewModel.Start(Dispatcher);
    };
    Closed += (_, _) =>
    {
      _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
      _viewModel.Dispose();
    };
  }

  private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
  {
    if (e.PropertyName == nameof(MainViewModel.IsCompactMode))
    {
      ApplyWindowModeSizing(clampToScreen: true);
    }
    else if (e.PropertyName is nameof(MainViewModel.HasAttachedProcess)
             or nameof(MainViewModel.ActiveDrawerSection))
    {
      Dispatcher.BeginInvoke(ClampToWorkArea, DispatcherPriority.Loaded);
    }
  }

  private void ApplyWindowModeSizing(bool clampToScreen)
  {
    if (_viewModel.IsCompactMode)
    {
      Width = double.NaN;
      SizeToContent = SizeToContent.WidthAndHeight;
    }
    else
    {
      SizeToContent = SizeToContent.Height;
      Width = NormalModeWidth;
    }

    if (clampToScreen)
      Dispatcher.BeginInvoke(ClampToWorkArea, DispatcherPriority.Loaded);
  }

  private void ClampToWorkArea()
  {
    if (!IsLoaded)
      return;

    Rect workArea = SystemParameters.WorkArea;
    if (Left + ActualWidth > workArea.Right)
      Left = Math.Max(workArea.Left, workArea.Right - ActualWidth);
    if (Top + ActualHeight > workArea.Bottom)
      Top = Math.Max(workArea.Top, workArea.Bottom - ActualHeight);
    if (Left < workArea.Left)
      Left = workArea.Left;
    if (Top < workArea.Top)
      Top = workArea.Top;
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

  private void ToggleModeButton_Click(object sender, RoutedEventArgs e)
  {
    _viewModel.ToggleDisplayMode();
  }

  private void AboutMenuButton_Click(object sender, RoutedEventArgs e)
  {
    _viewModel.OpenAboutSection();
  }

  private async void AttachMenuButton_Click(object sender, RoutedEventArgs e)
  {
    await _viewModel.OpenAttachSectionAsync();
  }

  private async void RefreshWindowsButton_Click(object sender, RoutedEventArgs e)
  {
    await _viewModel.RefreshActiveWindowsAsync();
  }

  private void AttachWindowItem_Click(object sender, RoutedEventArgs e)
  {
    if (sender is Button { Tag: AttachableWindowItem item })
      _viewModel.AttachToProcess(item);
  }

  private void DetachProcessButton_Click(object sender, RoutedEventArgs e)
  {
    _viewModel.DetachProcess();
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
    try
    {
      await _viewModel.CheckForUpdatesManualAsync(Dispatcher);
    }
    catch (OperationCanceledException)
    {
      // Window closed during check.
    }
  }

  private async void ConfirmUpdateButton_Click(object sender, RoutedEventArgs e)
  {
    try
    {
      await _viewModel.ConfirmAndInstallUpdateAsync(Dispatcher);
    }
    catch (OperationCanceledException)
    {
      // Window closed during update download.
    }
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
