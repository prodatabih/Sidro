using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Sidro.Tray.Services;

/// <summary>
/// Copies vault secrets to the Windows clipboard while setting the documented
/// Windows Clipboard History & Cloud Clipboard exclusion formats, and clears
/// the clipboard after 30 seconds if the secret is still present.
/// </summary>
public sealed class SecureClipboardHelper : IDisposable
{
    private const string ExcludeMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeHistoryFormat = "CanIncludeInClipboardHistory";
    private const string CanUploadCloudFormat = "CanUploadToCloudClipboard";

    private readonly DispatcherTimer _clearTimer;
    private string? _lastCopiedSecret;

    public SecureClipboardHelper()
    {
        _clearTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _clearTimer.Tick += OnClearTimerTick;
    }

    public void CopySecret(string secret)
    {
        if (string.IsNullOrEmpty(secret))
            return;

        _clearTimer.Stop();
        _lastCopiedSecret = secret;

        try
        {
            var data = new System.Windows.DataObject();
            data.SetData(System.Windows.DataFormats.UnicodeText, secret);
            data.SetData(ExcludeMonitorFormat, new MemoryStream(BitConverter.GetBytes(1)));
            data.SetData(CanIncludeHistoryFormat, new MemoryStream(BitConverter.GetBytes(0)));
            data.SetData(CanUploadCloudFormat, new MemoryStream(BitConverter.GetBytes(0)));
            System.Windows.Clipboard.SetDataObject(data, true);
        }
        catch
        {
            // Fallback to plain set if clipboard is briefly locked by another process
            try { System.Windows.Clipboard.SetText(secret); } catch { /* ignore */ }
        }

        _clearTimer.Start();
    }

    public void ClearNowIfOwned()
    {
        _clearTimer.Stop();
        var expected = _lastCopiedSecret;
        _lastCopiedSecret = null;

        if (string.IsNullOrEmpty(expected))
            return;

        try
        {
            if (System.Windows.Clipboard.ContainsText() &&
                string.Equals(System.Windows.Clipboard.GetText(), expected, StringComparison.Ordinal))
            {
                System.Windows.Clipboard.Clear();
            }
        }
        catch
        {
            // Clipboard may be locked by another application
        }
    }

    private void OnClearTimerTick(object? sender, EventArgs e)
    {
        ClearNowIfOwned();
    }

    public void Dispose()
    {
        ClearNowIfOwned();
    }
}
