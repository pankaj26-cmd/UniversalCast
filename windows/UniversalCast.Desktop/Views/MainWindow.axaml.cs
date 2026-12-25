using Avalonia.Controls;
using Avalonia.Input;
using UniversalCast.Desktop.ViewModels;

namespace UniversalCast.Desktop.Views;

public partial class MainWindow : Window
{
    private WindowState _previousState = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.FullScreenRequested += ApplyFullScreen;
            }
        };
        KeyDown += OnWindowKeyDown;
    }

    private void ApplyFullScreen(bool enable)
    {
        if (enable)
        {
            if (WindowState != WindowState.FullScreen)
                _previousState = WindowState;
            WindowState = WindowState.FullScreen;
        }
        else if (WindowState == WindowState.FullScreen)
        {
            WindowState = _previousState == WindowState.FullScreen ? WindowState.Normal : _previousState;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (e.Key == Key.F11)
        {
            vm.ToggleReceiverFullScreenCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && vm.IsReceiverFullScreen)
        {
            vm.ExitReceiverFullScreenCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnVideoDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.ToggleReceiverFullScreenCommand.Execute(null);
            e.Handled = true;
        }
    }
}
