using System.Text.Json;
using SplashDown.Cloud.Live;

namespace SplashDown.Cloud.Tests;

public class SplashDownLiveToolsTests
{
    private static LiveToolCall Call(string name, string argsJson)
    {
        using var document = JsonDocument.Parse(argsJson);
        return new LiveToolCall("call-1", name, document.RootElement.Clone());
    }

    [Theory]
    [InlineData("click_element", """{"target":"btn-save"}""", "click_element")]
    [InlineData("click_coords", """{"x":0.5,"y":0.25}""", "click_coords")]
    [InlineData("type_text", """{"text":"hello","target":"editor"}""", "type_text")]
    [InlineData("key_combo", """{"keys":"ctrl+s"}""", "key_combo")]
    [InlineData("scroll", """{"direction":"down","amount":2}""", "scroll")]
    [InlineData("drag", """{"fromX":0,"fromY":0,"toX":1,"toY":1}""", "drag")]
    [InlineData("launch_app", """{"app":"notepad.exe"}""", "launch_app")]
    [InlineData("open_url", """{"url":"https://example.com"}""", "open_url")]
    public void MapsAllSafeCatalogTools(string tool, string args, string expectedAction)
    {
        var mapped = SplashDownLiveTools.MapToolCall(Call(tool, args));

        Assert.Equal(LiveToolActionKind.ExecuteIntent, mapped.Kind);
        Assert.Equal(expectedAction, mapped.Intent!.ActionType);
    }

    [Fact]
    public void MapsConsultDoneAndCannotDo()
    {
        Assert.Equal(
            LiveToolActionKind.ConsultPlanner,
            SplashDownLiveTools.MapToolCall(Call("consult_planner", """{"question":"which button?"}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Done,
            SplashDownLiveTools.MapToolCall(Call("done", """{"summary":"Finished."}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.CannotDo,
            SplashDownLiveTools.MapToolCall(Call("cannot_do", """{"reason":"unsafe"}""")).Kind);
    }

    [Fact]
    public void ReadsNumericStringsAndSanitizesNonFiniteValues()
    {
        var numericString = SplashDownLiveTools.MapToolCall(
            Call("click_coords", """{"x":"0.25","y":"0.75"}"""));
        Assert.Equal("0.25", numericString.Intent!.Parameters["x"]);
        Assert.Equal("0.75", numericString.Intent.Parameters["y"]);

        var nonFinite = SplashDownLiveTools.MapToolCall(
            Call("click_coords", """{"x":"NaN","y":"Infinity"}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, nonFinite.Kind);
        Assert.Equal("0", nonFinite.Intent!.Parameters["x"]);
        Assert.Equal("0", nonFinite.Intent.Parameters["y"]);
    }

    [Theory]
    [InlineData("click_element", """{}""")]
    [InlineData("click_coords", """{"x":0.5}""")]
    [InlineData("type_text", """{}""")]
    [InlineData("key_combo", """{}""")]
    [InlineData("drag", """{"fromX":0,"fromY":0}""")]
    [InlineData("launch_app", """{}""")]
    [InlineData("open_url", """{}""")]
    [InlineData("done", """{}""")]
    [InlineData("cannot_do", """{}""")]
    [InlineData("wat", """{}""")]
    public void MissingRequiredOrUnknownTool_ReturnsInvalid_NotThrow(string tool, string args)
    {
        var mapped = SplashDownLiveTools.MapToolCall(Call(tool, args));

        Assert.Equal(LiveToolActionKind.Invalid, mapped.Kind);
        Assert.False(string.IsNullOrWhiteSpace(mapped.Error));
    }

    [Theory]
    [InlineData("""{"target":"btn-save","x":0.5}""")]
    [InlineData("""{"target":"btn-save","y":0.5}""")]
    [InlineData("""{"target":"btn-save","x":1.5,"y":0.5}""")]
    [InlineData("""{"target":"btn-save","x":-0.1,"y":0.5}""")]
    [InlineData("""{"target":"btn-save","x":"NaN","y":0.5}""")]
    [InlineData("""{"target":"btn-save","x":0.5,"y":"Infinity"}""")]
    public void ClickElement_InvalidCoordinates_ReturnsInvalid_WithoutMalformedParams(string args)
    {
        var mapped = SplashDownLiveTools.MapToolCall(Call("click_element", args));

        Assert.Equal(LiveToolActionKind.Invalid, mapped.Kind);
        Assert.Equal(
            "x and y must both be normalized floats in 0.0..1.0; " +
            "omit both to click by element target name/id.",
            mapped.Error);
    }

    [Fact]
    public void ToolsMatchSafeCatalogSurface()
    {
        var tools = SplashDownLiveTools.CreateHybridTools();

        Assert.Equal(11, tools.Count);
        Assert.Contains(tools, tool => tool.Name == "click_element");
        Assert.Contains(tools, tool => tool.Name == "consult_planner");
        Assert.Contains(tools, tool => tool.Name == "done");
        Assert.Contains(tools, tool => tool.Name == "cannot_do");
        Assert.Contains("normalized", SplashDownLiveTools.BuildHybridSystemInstruction(), StringComparison.OrdinalIgnoreCase);
    }
}
