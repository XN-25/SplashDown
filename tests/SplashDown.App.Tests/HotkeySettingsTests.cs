using SplashDown.App;

namespace SplashDown.App.Tests;

public class HotkeySettingsTests
{
    [Theory]
    [InlineData("Ctrl+Alt+Space", "Ctrl+Alt+Space")]
    [InlineData("ctrl + shift + v", "Ctrl+Shift+V")]
    [InlineData("Alt+F2", "Alt+F2")]
    [InlineData("Win+Enter", "Win+Enter")]
    [InlineData("Ctrl+9", "Ctrl+9")]
    public void TryParse_ValidText_ProducesCanonicalDisplay(string text, string expected)
    {
        Assert.True(HotkeySettings.TryParse(text, out var settings, out var error));

        Assert.Null(error);
        Assert.Equal(expected, settings.DisplayText);
        Assert.True((settings.Modifiers & HotkeyModifiers.NoRepeat) != 0);
    }

    [Theory]
    [InlineData("Space")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Ctrl+NotAKey")]
    [InlineData("Ctrl+F13")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParse_MissingPartsOrInvalidKey_Fails(string? text)
    {
        Assert.False(HotkeySettings.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
