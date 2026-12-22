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

    /// <summary>
    /// Parses a user-entered shortcut such as <c>Ctrl+Alt+Space</c>,
    /// <c>ctrl + shift + v</c> or <c>Alt+F2</c>. Requires at least one modifier
    /// and exactly one supported key; registration modifiers always include
    /// <see cref="HotkeyModifiers.NoRepeat"/>.
    /// </summary>
    public static bool TryParse(
        string? text,
        out HotkeySettings settings,
        out string? error)
    {
        settings = new HotkeySettings();
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Enter a shortcut.";
            return false;
        }

        var parts = text.Split(
            '+',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            error = "Use at least one modifier and one key.";
            return false;
        }

        var modifiers = HotkeyModifiers.NoRepeat;
        uint? virtualKey = null;
        foreach (var part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= HotkeyModifiers.Control;
                    continue;
                case "alt":
                    modifiers |= HotkeyModifiers.Alt;
                    continue;
                case "shift":
                    modifiers |= HotkeyModifiers.Shift;
                    continue;
                case "win":
                case "windows":
                    modifiers |= HotkeyModifiers.Windows;
                    continue;
            }

            if (virtualKey is not null)
            {
                error = "Use exactly one key.";
                return false;
            }

            if (!TryParseKey(part, out var key))
            {
                error = $"'{part}' is not a supported key.";
                return false;
            }

            virtualKey = key;
        }

        if ((modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Alt |
                          HotkeyModifiers.Shift | HotkeyModifiers.Windows)) == 0)
        {
            error = "Use at least one modifier (Ctrl, Alt, Shift or Win).";
            return false;
        }

        if (virtualKey is null)
        {
            error = "Add a key, for example Space, K or F2.";
            return false;
        }

        settings = new HotkeySettings
        {
            Modifiers = modifiers,
            VirtualKey = virtualKey.Value
        };
        return true;
    }

    private static bool TryParseKey(string text, out uint virtualKey)
    {
        virtualKey = 0;
        var trimmed = text.Trim();
        if (trimmed.Length == 1)
        {
            var character = char.ToUpperInvariant(trimmed[0]);
            if ((character >= 'A' && character <= 'Z') ||
                (character >= '0' && character <= '9'))
            {
                virtualKey = character;
                return true;
            }
        }

        switch (trimmed.ToLowerInvariant())
        {
            case "space":
                virtualKey = 0x20;
                return true;
            case "tab":
                virtualKey = 0x09;
                return true;
            case "enter":
            case "return":
                virtualKey = 0x0D;
                return true;
        }

        if (trimmed.Length is 2 or 3 &&
            (trimmed[0] is 'f' or 'F') &&
            int.TryParse(trimmed[1..], out var function) &&
            function >= 1 &&
            function <= 12)
        {
            virtualKey = (uint)(0x70 + function - 1);
            return true;
        }

        return false;
    }

    private static string GetKeyName(uint virtualKey)
    {
        if (virtualKey == 0x20)
        {
            return "Space";
        }

        if (virtualKey == 0x09)
        {
            return "Tab";
        }

        if (virtualKey == 0x0D)
        {
            return "Enter";
        }

        if (virtualKey >= 0x70 && virtualKey <= 0x7B)
        {
            return $"F{virtualKey - 0x70 + 1}";
        }

        if ((virtualKey >= 0x30 && virtualKey <= 0x39) ||
            (virtualKey >= 0x41 && virtualKey <= 0x5A))
        {
            return ((char)virtualKey).ToString();
        }

        return $"0x{virtualKey:X2}";
    }
}
