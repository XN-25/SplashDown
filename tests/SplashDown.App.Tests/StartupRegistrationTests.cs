using SplashDown.App;

namespace SplashDown.App.Tests;

public class StartupRegistrationTests
{
    private sealed class FakeStartupRegistration : IStartupRegistration
    {
        public bool Enabled { get; set; }

        public bool ShouldFail { get; set; }

        public bool IsEnabled() => Enabled;

        public bool TrySetEnabled(bool enabled, out string? error)
        {
            if (ShouldFail)
            {
                error = "Couldn't update Windows startup.";
                return false;
            }

            Enabled = enabled;
            error = null;
            return true;
        }
    }

    [Fact]
    public void BuildCommand_QuotesExecutablePath()
    {
        Assert.Equal(
            "\"C:\\Apps\\SplashDown.exe\"",
            WindowsStartupRegistration.BuildCommand(@"C:\Apps\SplashDown.exe"));
        Assert.Equal("\"\"", WindowsStartupRegistration.BuildCommand("  "));
    }

    [Fact]
    public void ApplyOpenAtLogin_Success_PersistsRequestedValue()
    {
        var registration = new FakeStartupRegistration();

        var applied = HudOutcome.ApplyOpenAtLogin(
            registration,
            requested: true,
            current: false,
            out var error);

        Assert.True(applied);
        Assert.True(registration.Enabled);
        Assert.Null(error);
    }

    [Fact]
    public void ApplyOpenAtLogin_Failure_RollsBackToCurrentValue()
    {
        var registration = new FakeStartupRegistration { ShouldFail = true };

        var applied = HudOutcome.ApplyOpenAtLogin(
            registration,
            requested: true,
            current: false,
            out var error);

        Assert.False(applied);
        Assert.False(registration.Enabled);
        Assert.Equal("Couldn't update Windows startup.", error);
    }
}
