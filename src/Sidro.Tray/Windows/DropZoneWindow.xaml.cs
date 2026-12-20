using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Sidro.Tray.Services;

namespace Sidro.Tray.Windows;

public partial class DropZoneWindow : Window
{
    private readonly Func<List<DroppedPayload>, bool, Task> _onDropFiles;
    private readonly Action _onOpenApp;
    private readonly Action _onQuickCapture;
    private readonly Action _onOpenVault;
    private readonly Action _onOpenWatchedFolder;
    private readonly Action _onHideDropZone;
    private readonly Action _onExitApp;

    private static readonly SolidColorBrush IdleBg = new(System.Windows.Media.Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush IdleBorder = new(System.Windows.Media.Color.FromRgb(0xCB, 0xD5, 0xE1));
    private static readonly SolidColorBrush HoverBg = new(System.Windows.Media.Color.FromRgb(0xE6, 0xF4, 0xF1));
    private static readonly SolidColorBrush HoverBorder = new(System.Windows.Media.Color.FromRgb(0x0F, 0x76, 0x6E));
    private static readonly SolidColorBrush PrivateBg = new(System.Windows.Media.Color.FromRgb(0xFE, 0xF2, 0xF2));
    private static readonly SolidColorBrush PrivateBorder = new(System.Windows.Media.Color.FromRgb(0xDC, 0x26, 0x26));

    public DropZoneWindow(
        Func<List<DroppedPayload>, bool, Task> onDropFiles,
        Action onOpenApp,
        Action onQuickCapture,
        Action onOpenVault,
        Action onOpenWatchedFolder,
        Action onHideDropZone,
        Action onExitApp)
    {
        InitializeComponent();
        _onDropFiles = onDropFiles;
        _onOpenApp = onOpenApp;
        _onQuickCapture = onQuickCapture;
        _onOpenVault = onOpenVault;
        _onOpenWatchedFolder = onOpenWatchedFolder;
        _onHideDropZone = onHideDropZone;
        _onExitApp = onExitApp;

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 18;
        Top = workArea.Bottom - Height - 18;
    }

    public void UpdateHotkeyLabel(string hotkey)
    {
        MenuQuickCaptureItem.Header = $"Brzi unos ({hotkey})";
    }

    private void MenuOpen_Click(object sender, RoutedEventArgs e) => _onOpenApp();
    private void MenuQuickCapture_Click(object sender, RoutedEventArgs e) => _onQuickCapture();
    private void MenuOpenVault_Click(object sender, RoutedEventArgs e) => _onOpenVault();
    private void MenuWatchedFolder_Click(object sender, RoutedEventArgs e) => _onOpenWatchedFolder();
    private void MenuHideDropZone_Click(object sender, RoutedEventArgs e) => _onHideDropZone();
    private void MenuExit_Click(object sender, RoutedEventArgs e) => _onExitApp();

    private void Window_DragEnter(object sender, System.Windows.DragEventArgs e)
    {
        UpdateDragVisual(e);
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        UpdateDragVisual(e);
    }

    private void Window_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        ResetVisual();
    }

    private async void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        e.Handled = true;
        var isPrivate = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        ResetVisual();

        var payloads = OutlookOleDropHelper.ExtractPayloads(e.Data);
        if (payloads.Count > 0)
        {
            await _onDropFiles(payloads, isPrivate);
        }
    }

    private void UpdateDragVisual(System.Windows.DragEventArgs e)
    {
        if (OutlookOleDropHelper.CanAccept(e.Data))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            var isPrivate = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            PillBorder.Background = isPrivate ? PrivateBg : HoverBg;
            PillBorder.BorderBrush = isPrivate ? PrivateBorder : HoverBorder;
            LabelText.Text = isPrivate ? "Privatno!" : "Spusti ovdje";
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void ResetVisual()
    {
        PillBorder.Background = IdleBg;
        PillBorder.BorderBrush = IdleBorder;
        LabelText.Text = "Sidro · Spusti";
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1)
        {
            DragMove();
        }
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _onOpenApp();
    }
}
