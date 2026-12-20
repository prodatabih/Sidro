namespace Sidro.Api.Services;

public sealed record HotkeyApplyResult(bool Supported, bool Registered, string ActiveHotkey, string? Message);

/// <summary>
/// Optional callback registered by Sidro.Tray so changing the hotkey in Web UI Settings
/// re-registers the Windows global hotkey immediately without restarting the app.
/// </summary>
public interface IHotkeyRebindHandler
{
    HotkeyApplyResult TryApplyHotkey(string requestedHotkey);
}

public sealed class NoOpHotkeyRebindHandler : IHotkeyRebindHandler
{
    public HotkeyApplyResult TryApplyHotkey(string requestedHotkey) =>
        new(Supported: false, Registered: true, ActiveHotkey: requestedHotkey, Message: null);
}
