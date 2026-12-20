using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Sidro.Tray.Services;

public sealed record HotkeyRegistrationResult(bool Success, string NormalizedHotkey, string? ErrorMessage);

public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0x51D0;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly HwndSource _hwndSource;
    private bool _registered;
    private uint _activeModifiers;
    private uint _activeVk;

    public event Action? HotkeyPressed;
    public string ActiveHotkey { get; private set; } = "Ctrl+Alt+Space";

    public GlobalHotkeyManager()
    {
        var parameters = new HwndSourceParameters("SidroHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    public HotkeyRegistrationResult TryRegister(string hotkeySpec)
    {
        if (!TryParseHotkey(hotkeySpec, out var modifiers, out var vk, out var normalized))
        {
            return new HotkeyRegistrationResult(
                false,
                ActiveHotkey,
                $"Format prečice '{hotkeySpec}' nije podržan. Koristi npr. Ctrl+Alt+S ili Ctrl+Alt+Space.");
        }

        // Remember previous working binding so we can restore it if the new one is taken
        var hadPrevious = _registered;
        var prevModifiers = _activeModifiers;
        var prevVk = _activeVk;
        var prevLabel = ActiveHotkey;

        Unregister();

        if (RegisterHotKey(_hwndSource.Handle, HotkeyId, modifiers | ModNoRepeat, vk))
        {
            _registered = true;
            _activeModifiers = modifiers;
            _activeVk = vk;
            ActiveHotkey = normalized;
            return new HotkeyRegistrationResult(true, normalized, null);
        }

        // Restore previous binding so user isn't left without a working hotkey
        if (hadPrevious && RegisterHotKey(_hwndSource.Handle, HotkeyId, prevModifiers | ModNoRepeat, prevVk))
        {
            _registered = true;
            _activeModifiers = prevModifiers;
            _activeVk = prevVk;
            ActiveHotkey = prevLabel;
        }

        return new HotkeyRegistrationResult(
            false,
            ActiveHotkey,
            $"Prečica {normalized} je zauzeta drugim programom u Windowsu. Pokušaj npr. Ctrl+Alt+Q ili Ctrl+Shift+Space.");
    }

    public void Unregister()
    {
        if (_registered)
        {
            UnregisterHotKey(_hwndSource.Handle, HotkeyId);
            _registered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            HotkeyPressed?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public static bool TryParseHotkey(string? spec, out uint modifiers, out uint vk, out string normalized)
    {
        modifiers = 0;
        vk = 0;
        normalized = string.Empty;

        if (string.IsNullOrWhiteSpace(spec))
            return false;

        var keyLabel = string.Empty;
        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawPart in parts)
        {
            var part = rawPart.ToUpperInvariant();
            switch (part)
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModControl;
                    break;
                case "ALT":
                    modifiers |= ModAlt;
                    break;
                case "SHIFT":
                    modifiers |= ModShift;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModWin;
                    break;
                case "SPACE":
                    vk = 0x20;
                    keyLabel = "Space";
                    break;
                default:
                    if (part.Length == 1 && ((part[0] >= 'A' && part[0] <= 'Z') || (part[0] >= '0' && part[0] <= '9')))
                    {
                        vk = part[0];
                        keyLabel = part;
                    }
                    else if (part.StartsWith('F') && int.TryParse(part[1..], out var fn) && fn is >= 1 and <= 12)
                    {
                        vk = (uint)(0x70 + (fn - 1));
                        keyLabel = $"F{fn}";
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }
        }

        if (modifiers == 0 || vk == 0)
            return false;

        var normParts = new List<string>(4);
        if ((modifiers & ModControl) != 0) normParts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) normParts.Add("Alt");
        if ((modifiers & ModShift) != 0) normParts.Add("Shift");
        if ((modifiers & ModWin) != 0) normParts.Add("Win");
        normParts.Add(keyLabel);
        normalized = string.Join('+', normParts);

        return true;
    }

    public void Dispose()
    {
        Unregister();
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
