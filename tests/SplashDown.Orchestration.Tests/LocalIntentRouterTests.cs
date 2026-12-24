using SplashDown.Core.Models;
using SplashDown.Orchestration;

namespace SplashDown.Orchestration.Tests;

public class LocalIntentRouterTests
{
    private static readonly LocalIntentRouter Router = new();

    [Theory]
    [InlineData("open notepad", "launch_app", "notepad.exe")]
    [InlineData("  open notepad  ", "launch_app", "notepad.exe")]
    [InlineData("open calculator", "launch_app", "calc.exe")]
    [InlineData("open paint", "launch_app", "mspaint.exe")]
    [InlineData("open explorer", "launch_app", "explorer.exe")]
    [InlineData("open settings", "launch_app", "ms-settings:")]
    [InlineData("scroll up", "scroll", "up")]
    [InlineData("scroll down", "scroll", "down")]
    [InlineData("scroll down 5", "scroll", "down")]
    [InlineData("zoom in", "key_combo", "ctrl+=")]
    [InlineData("zoom out", "key_combo", "ctrl+-")]
    [InlineData("next tab", "key_combo", "ctrl+tab")]
    [InlineData("previous tab", "key_combo", "ctrl+shift+tab")]
    [InlineData("double click", "click_element", "")]
    [InlineData("bold the selection", "key_combo", "ctrl+b")]
    [InlineData("lock my pc", "system_power", "lock")]
    [InlineData("lock screen", "system_power", "lock")]
    [InlineData("sleep my laptop", "system_power", "sleep")]
    [InlineData("restart my pc", "system_power", "restart")]
    [InlineData("shutdown my laptop", "system_power", "shutdown")]
    [InlineData("shut down my pc", "system_power", "shutdown")]
    public void Accepts_CompleteSimpleDirective(
        string command,
        string expectedAction,
        string expectedTarget)
    {
        var routed = Router.TryRoute(command, out var intents);

        Assert.True(routed);
        var intent = Assert.Single(intents);
        Assert.Equal(expectedAction, intent.ActionType);
        Assert.Equal(expectedTarget, intent.Target);
    }

    [Fact]
    public void Scroll_WithAmount_RecordsParsedAmount()
    {
        Assert.True(Router.TryRoute("scroll down 12", out var intents));

        var intent = Assert.Single(intents);
        Assert.Equal("scroll", intent.ActionType);
        Assert.Equal("down", intent.Parameters["direction"]);
        Assert.Equal("12", intent.Parameters["amount"]);
    }

    [Fact]
    public void SystemPower_RecordsVettedActionParameter()
    {
        Assert.True(Router.TryRoute("shutdown my laptop", out var intents));

        var intent = Assert.Single(intents);
        Assert.Equal("system_power", intent.ActionType);
        Assert.Equal("shutdown", intent.Target);
        Assert.Equal("shutdown", intent.Parameters["action"]);
    }

    [Theory]
    [InlineData("open the site and buy tickets")]
    [InlineData("please open notepad then type hi")]
    [InlineData("open notepad, then type hi")]
    [InlineData("open notepad; type hi")]
    [InlineData("open notepad then type hi")]
    [InlineData("open the site")]
    [InlineData("open unknownapp")]
    [InlineData("open")]
    [InlineData("scroll down and click")]
    [InlineData("scroll down 5 then open notepad")]
    [InlineData("scroll down 0")]
    [InlineData("zoom in and scroll down")]
    [InlineData("next tab then close")]
    [InlineData("previous tab and zoom in")]
    [InlineData("double click and type")]
    [InlineData("bold the selection then save")]
    [InlineData("type hello")]
    [InlineData("shutdown now")]
    [InlineData("lock my pc and open notepad")]
    [InlineData("restart the computer")]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_ClausesUnknownAppsAndBareVerbs(string command)
    {
        var routed = Router.TryRoute(command, out var intents);

        Assert.False(routed);
        Assert.Empty(intents);
    }
}
