using System.Collections.Generic;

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

    public string DisplayText
    {
        get
        {
            var parts = new List<string>();
            if ((Modifiers & HotkeyModifiers.Control) != 0)
            {
                parts.Add("Ctrl");
            }

            if ((Modifiers & HotkeyModifiers.Alt) != 0)
            {
                parts.Add("Alt");
            }

            if ((Modifiers & HotkeyModifiers.Shift) != 0)
            {
                parts.Add("Shift");
            }

            if ((Modifiers & HotkeyModifiers.Windows) != 0)
            {
                parts.Add("Win");
            }

            parts.Add(GetKeyName(VirtualKey));
            return string.Join("+", parts);
        }
    }

    private static string GetKeyName(uint virtualKey)
    {
        if (virtualKey == 0x20)
        {
            return "Space";
        }

        if ((virtualKey >= 0x30 && virtualKey <= 0x39) ||
            (virtualKey >= 0x41 && virtualKey <= 0x5A))
        {
            return ((char)virtualKey).ToString();
        }

        return $"0x{virtualKey:X2}";
    }
}
