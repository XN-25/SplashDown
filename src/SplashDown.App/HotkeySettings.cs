namespace SplashDown.App;

[Flags]
public enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Windows = 0x0008,
    NoRepeat = 0x4000
}

public sealed class HotkeySettings
{
    // Change these defaults if Ctrl+Alt+Space conflicts with the user's existing shortcuts.
    public HotkeyModifiers Modifiers { get; init; } =
        HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.NoRepeat;

    public uint VirtualKey { get; init; } = 0x20; // VK_SPACE
}
