using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Sidro.Tray.Services;

namespace Sidro.Tray.Windows;

public partial class QuickCaptureWindow : Window
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private readonly Func<string, Task> _onSubmitText;
    private readonly Func<List<DroppedPayload>, bool, Task> _onDropFiles;
    private bool _submitting;

    public QuickCaptureWindow(
        Func<string, Task> onSubmitText,
        Func<List<DroppedPayload>, bool, Task> onDropFiles)
    {
        InitializeComponent();
        _onSubmitText = onSubmitText;
        _onDropFiles = onDropFiles;
    }

    public void OpenCentered()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + Math.Max(80, workArea.Height * 0.22);

        CaptureInput.Text = string.Empty;
        PlaceholderText.Visibility = Visibility.Visible;
        _submitting = false;

        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(hwnd);
        }
        Activate();
        CaptureInput.Focus();
        Keyboard.Focus(CaptureInput);
    }

    private void CaptureInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderText.Visibility = string.IsNullOrEmpty(CaptureInput.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
            return;
        }

        if (e.Key == Key.Enter && !_submitting)
        {
            e.Handled = true;
            var raw = CaptureInput.Text.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                Hide();
                return;
            }

            _submitting = true;
            Hide();
            await _onSubmitText(raw);
            _submitting = false;
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (IsVisible && !_submitting)
        {
            Hide();
        }
    }

    private void Window_PreviewDragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = OutlookOleDropHelper.CanAccept(e.Data)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        e.Handled = true;
        var isPrivate = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var payloads = OutlookOleDropHelper.ExtractPayloads(e.Data);
        Hide();
        if (payloads.Count > 0)
        {
            await _onDropFiles(payloads, isPrivate);
        }
    }
}
