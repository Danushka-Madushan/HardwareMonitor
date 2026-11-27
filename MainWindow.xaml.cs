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
