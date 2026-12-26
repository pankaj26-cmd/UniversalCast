using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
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

        // Always allow F11 & Escape even inside text boxes
        if (e.Key == Key.F11)
        {
            vm.ToggleReceiverFullScreenCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (vm.IsChatOpen)
            {
                vm.CloseChatCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (vm.IsRemoteFilesOpen)
            {
                vm.CloseRemoteFilesBrowserCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (vm.IsReceiverFullScreen)
            {
                vm.ExitReceiverFullScreenCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        // Skip single-key shortcuts when typing inside a TextBox or ComboBox
        if (FocusManager?.GetFocusedElement() is TextBox)
            return;

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (ctrl && shift && e.Key == Key.S)
        {
            vm.StopReceiveModeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
            case Key.K:
                vm.SendReceiverMediaActionCommand.Execute("play_pause");
                e.Handled = true;
                break;
            case Key.Left:
                vm.SendReceiverMediaActionCommand.Execute(shift ? "prev" : "seek_back");
                e.Handled = true;
                break;
            case Key.J:
                vm.SendReceiverMediaActionCommand.Execute("prev");
                e.Handled = true;
                break;
            case Key.Right:
                vm.SendReceiverMediaActionCommand.Execute(shift ? "next" : "seek_forward");
                e.Handled = true;
                break;
            case Key.L:
                vm.SendReceiverMediaActionCommand.Execute("next");
                e.Handled = true;
                break;
            case Key.Up:
                vm.SendReceiverMediaActionCommand.Execute("vol_up");
                e.Handled = true;
                break;
            case Key.Down:
                vm.SendReceiverMediaActionCommand.Execute("vol_down");
                e.Handled = true;
                break;
            case Key.M:
                vm.SendReceiverMediaActionCommand.Execute("mute");
                e.Handled = true;
                break;
            case Key.A:
                vm.ToggleReceiverAudioMuteCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.T:
                vm.ToggleTalkMicCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.C:
                vm.ToggleChatCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F:
                vm.ToggleVideoFitCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.B:
                vm.OpenRemoteFilesBrowserCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.H:
                vm.ToggleFullScreenControlsCommand.Execute(null);
                e.Handled = true;
                break;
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
