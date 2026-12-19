using System.Windows;
using System.Windows.Threading;

namespace Sidro.Tray.Windows;

public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _timer;

    public ToastWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            Hide();
        };
    }

    public void ShowMessage(string message, int durationMs = 1600)
    {
        _timer.Stop();
        MessageText.Text = message;
        UpdateLayout();

        var workArea = SystemParameters.WorkArea;
        Show();
        Left = workArea.Right - ActualWidth - 18;
        Top = workArea.Bottom - ActualHeight - 70;

        _timer.Interval = TimeSpan.FromMilliseconds(durationMs);
        _timer.Start();
    }
}
