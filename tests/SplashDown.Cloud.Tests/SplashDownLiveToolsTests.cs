using System.Text.Json;
using SplashDown.Cloud.Adapters;
using SplashDown.Cloud.Live;

namespace SplashDown.Cloud.Tests;

public class SplashDownLiveToolsTests
{
    private const string OptionalSearchTip =
        "When what you are looking for is not immediately visible, strongly prefer using Ctrl+F on websites and documents to find it instantly, or use the site's or app's built-in search bar or scroll down to bring it into view. If an in-page or in-app search keyword yields no matches, try alternative keywords or synonyms (for in-page Ctrl+F and in-app search bars only, never browser address-bar search) to locate the target. " +
        "Modal/menu first: if a blocking popup or error dialog (OK/Cancel) or an open dropdown/file menu is visible, click its button or press esc to clear it before clicking tabs or editors underneath. " +
        "Browser select dropdowns: to pick an option from a webpage dropdown (ComboBox / select element) when popup items aren't clickable tags, NEVER click options inside the floating popup list — focus changes auto-close it before clicks land. Instead pass the select tag directly to type(tag=..., text=\"exact option text\") (or click the dropdown once and use down + enter), then inspect the updated screenshot to verify the option is selected before clicking Submit. " +
        "Replace shortcut: in Notepad and editors, use ctrl+h for Find &amp; Replace (never ctrl+r).";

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
    [InlineData("system_power", """{"action":"lock"}""", "system_power")]
    public void MapsAllSafeCatalogTools(string tool, string args, string expectedAction)
    {
        var mapped = SplashDownLiveTools.MapToolCall(Call(tool, args));

        Assert.Equal(LiveToolActionKind.ExecuteIntent, mapped.Kind);
        Assert.Equal(expectedAction, mapped.Intent!.ActionType);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("sleep")]
    [InlineData("restart")]
    [InlineData("shutdown")]
    public void MapsSystemPowerAction(string action)
    {
        var mapped = SplashDownLiveTools.MapToolCall(
            Call("system_power", $$"""{"action":"{{action}}"}"""));

        Assert.Equal(LiveToolActionKind.ExecuteIntent, mapped.Kind);
        Assert.Equal("system_power", mapped.Intent!.ActionType);
        Assert.Equal(action, mapped.Intent.Target);
        Assert.Equal(action, mapped.Intent.Parameters["action"]);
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
    public void MapsClickTagAndTypeIntoTag()
    {
        var click = SplashDownLiveTools.MapToolCall(Call("click_tag", """{"tag":3}"""));
        Assert.Equal(LiveToolActionKind.ClickTag, click.Kind);
        Assert.Equal(3, click.Tag);
        Assert.Null(click.Intent);

        var type = SplashDownLiveTools.MapToolCall(
            Call("type_into_tag", """{"tag":4,"text":"hello","press_enter":true}"""));
        Assert.Equal(LiveToolActionKind.TypeIntoTag, type.Kind);
        Assert.Equal(4, type.Tag);
        Assert.Equal("hello", type.Text);
        Assert.True(type.PressEnter);
        Assert.Null(type.Intent);

        var typeWithoutEnter = SplashDownLiveTools.MapToolCall(
            Call("type_into_tag", """{"tag":5,"text":"world"}"""));
        Assert.Equal(LiveToolActionKind.TypeIntoTag, typeWithoutEnter.Kind);
        Assert.False(typeWithoutEnter.PressEnter);

        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("click_tag", """{"tag":0}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("type_into_tag", """{"tag":1}""")).Kind);
    }

    [Fact]
    public void MapsDoubleClickTools()
    {
        var tag = SplashDownLiveTools.MapToolCall(
            Call("double_click_tag", """{"tag":2}"""));
        Assert.Equal(LiveToolActionKind.ClickTag, tag.Kind);
        Assert.Equal(2, tag.Tag);
        Assert.Equal(2, tag.ClickCount);
        Assert.Null(tag.Intent);

        var coords = SplashDownLiveTools.MapToolCall(
            Call("double_click_coords", """{"x":0.5,"y":0.25}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, coords.Kind);
        Assert.Equal("click_coords", coords.Intent!.ActionType);
        Assert.Equal("2", coords.Intent.Parameters["count"]);
        Assert.Equal("0.5", coords.Intent.Parameters["x"]);
        Assert.Equal("0.25", coords.Intent.Parameters["y"]);

        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("double_click_tag", """{"tag":0}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("double_click_coords", """{"x":0.5}""")).Kind);
    }

    [Fact]
    public void MapsHoverTools()
    {
        var hoverTag = SplashDownLiveTools.MapToolCall(
            Call("hover_tag", """{"tag":3}"""));
        Assert.Equal(LiveToolActionKind.HoverTag, hoverTag.Kind);
        Assert.Equal(3, hoverTag.Tag);
        Assert.Null(hoverTag.Intent);

        var hoverCoords = SplashDownLiveTools.MapToolCall(
            Call("hover_coords", """{"x":0.5,"y":0.25}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, hoverCoords.Kind);
        Assert.Equal("hover", hoverCoords.Intent!.ActionType);
        Assert.Equal("0.5", hoverCoords.Intent.Parameters["x"]);
        Assert.Equal("0.25", hoverCoords.Intent.Parameters["y"]);

        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("hover_tag", """{}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("hover_tag", """{"tag":0}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("hover_coords", """{"x":0.5}""")).Kind);
    }

    [Fact]
    public void MapsFindFilesAndOpenFile()
    {
        var find = SplashDownLiveTools.MapToolCall(
            Call("find_files", """{"folder":"documents","query":"quarterly report"}"""));
        Assert.Equal(LiveToolActionKind.FindFiles, find.Kind);
        Assert.Equal("documents", find.Folder);
        Assert.Equal("quarterly report", find.Text);
        Assert.Null(find.Intent);

        var defaultFolder = SplashDownLiveTools.MapToolCall(
            Call("find_files", """{"query":"report"}"""));
        Assert.Equal(LiveToolActionKind.FindFiles, defaultFolder.Kind);
        Assert.Equal("downloads", defaultFolder.Folder);
        Assert.Equal("report", defaultFolder.Text);

        var open = SplashDownLiveTools.MapToolCall(
            Call("open_file", """{"path":"C:\\Users\\Test\\Documents\\report.pdf"}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, open.Kind);
        Assert.Equal("open_file", open.Intent!.ActionType);
        Assert.Equal(@"C:\Users\Test\Documents\report.pdf", open.Intent.Target);
        Assert.Equal(
            @"C:\Users\Test\Documents\report.pdf",
            open.Intent.Parameters["path"]);

        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("find_files", """{}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("open_file", """{}""")).Kind);
    }

    [Fact]
    public void MapsSaveNote()
    {
        var mapped = SplashDownLiveTools.MapToolCall(
            Call("save_note", """{"note":"  remembering this  "}"""));

        Assert.Equal(LiveToolActionKind.SaveNote, mapped.Kind);
        Assert.Equal("remembering this", mapped.Text);
        Assert.Null(mapped.Intent);

        var invalid = SplashDownLiveTools.MapToolCall(Call("save_note", """{"note":"   "}"""));
        Assert.Equal(LiveToolActionKind.Invalid, invalid.Kind);
        Assert.False(string.IsNullOrWhiteSpace(invalid.Error));
    }

    [Fact]
    public void MapsFocusWindow()
    {
        var focus = SplashDownLiveTools.MapToolCall(Call("focus_window", """{"app":"Stopwatch"}"""));

        Assert.Equal(LiveToolActionKind.FocusWindow, focus.Kind);
        Assert.Equal("Stopwatch", focus.Text);
        Assert.Null(focus.Intent);

        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("focus_window", """{}""")).Kind);
    }

    [Fact]
    public void MapsAppAction_WithAndWithoutText_AndRejectsEmptyAction()
    {
        var withText = SplashDownLiveTools.MapToolCall(
            Call("app_action", """{"action":"type_note","text":"hello there"}"""));
        Assert.Equal(LiveToolActionKind.AppAction, withText.Kind);
        Assert.Equal("type_note", withText.Id);
        Assert.Equal("hello there", withText.Text);
        Assert.Null(withText.Intent);

        var withoutText = SplashDownLiveTools.MapToolCall(
            Call("app_action", """{"action":"save"}"""));
        Assert.Equal(LiveToolActionKind.AppAction, withoutText.Kind);
        Assert.Equal("save", withoutText.Id);
        Assert.Null(withoutText.Text);

        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("app_action", """{}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("app_action", """{"action":"   "}""")).Kind);
    }

    [Fact]
    public void MapsAppAgent_ToTaskText_AndRejectsEmptyTask()
    {
        var mapped = SplashDownLiveTools.MapToolCall(
            Call("app_agent", """{"task":"  compute 11 then add 2  "}"""));
        Assert.Equal(LiveToolActionKind.AppAgent, mapped.Kind);
        Assert.Equal("compute 11 then add 2", mapped.Text);
        Assert.Null(mapped.Id);
        Assert.Null(mapped.Intent);

        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("app_agent", """{}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("app_agent", """{"task":"   "}""")).Kind);
    }

    [Fact]
    public void MapsReplaceTextFlag()
    {
        var replaceIntoTag = SplashDownLiveTools.MapToolCall(
            Call("type_into_tag", """{"tag":2,"text":"query","replace_text":true}"""));
        Assert.True(replaceIntoTag.Replace);

        var appendIntoTag = SplashDownLiveTools.MapToolCall(
            Call("type_into_tag", """{"tag":2,"text":"query"}"""));
        Assert.False(appendIntoTag.Replace);

        var replaceAtCoords = SplashDownLiveTools.MapToolCall(
            Call("type_at_coords", """{"text":"query","x":0.5,"y":0.5,"replace_text":true}"""));
        Assert.True(replaceAtCoords.Replace);
    }

    [Fact]
    public void MapsScrollCoordinates()
    {
        var normalized = SplashDownLiveTools.MapToolCall(
            Call("scroll", """{"direction":"down","amount":2,"x":0.9,"y":0.5}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, normalized.Kind);
        Assert.Equal("down", normalized.Intent!.Parameters["direction"]);
        Assert.Equal("2", normalized.Intent.Parameters["amount"]);
        Assert.Equal("0.9", normalized.Intent.Parameters["x"]);
        Assert.Equal("0.5", normalized.Intent.Parameters["y"]);

        var thousand = SplashDownLiveTools.MapToolCall(
            Call("scroll", """{"direction":"down","x":900,"y":500}"""));
        Assert.Equal("0.9", thousand.Intent!.Parameters["x"]);
        Assert.Equal("0.5", thousand.Intent.Parameters["y"]);

        var withoutPoint = SplashDownLiveTools.MapToolCall(
            Call("scroll", """{"direction":"up"}"""));
        Assert.False(withoutPoint.Intent!.Parameters.ContainsKey("x"));

        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("scroll", """{"direction":"down","x":0.5}""")).Kind);
    }

    [Fact]
    public void NormalizesZeroToThousandCoordinatesToZeroToOne()
    {
        var coords = SplashDownLiveTools.MapToolCall(
            Call("click_coords", """{"x":500,"y":250}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, coords.Kind);
        Assert.Equal("0.5", coords.Intent!.Parameters["x"]);
        Assert.Equal("0.25", coords.Intent.Parameters["y"]);

        var element = SplashDownLiveTools.MapToolCall(
            Call("click_element", """{"target":"btn-save","x":"250","y":750}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, element.Kind);
        Assert.Equal("0.25", element.Intent!.Parameters["x"]);
        Assert.Equal("0.75", element.Intent.Parameters["y"]);

        var oneThousand = SplashDownLiveTools.MapToolCall(
            Call("click_coords", """{"x":1000,"y":0}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, oneThousand.Kind);
        Assert.Equal("1", oneThousand.Intent!.Parameters["x"]);
        Assert.Equal("0", oneThousand.Intent.Parameters["y"]);

        var drag = SplashDownLiveTools.MapToolCall(
            Call("drag", """{"fromX":100,"fromY":200,"toX":900,"toY":800,"steps":5}"""));
        Assert.Equal(LiveToolActionKind.ExecuteIntent, drag.Kind);
        Assert.Equal("0.1", drag.Intent!.Parameters["fromX"]);
        Assert.Equal("0.2", drag.Intent.Parameters["fromY"]);
        Assert.Equal("0.9", drag.Intent.Parameters["toX"]);
        Assert.Equal("0.8", drag.Intent.Parameters["toY"]);
        Assert.Equal("5", drag.Intent.Parameters["steps"]);
    }

    [Fact]
    public void SanitizesNonFiniteCoordinates()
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
    [InlineData("system_power", """{}""")]
    [InlineData("system_power", """{"action":"hibernate"}""")]
    [InlineData("click_tag", """{}""")]
    [InlineData("hover_tag", """{}""")]
    [InlineData("hover_coords", """{}""")]
    [InlineData("type_into_tag", """{"tag":1}""")]
    [InlineData("type_into_tag", """{"tag":0,"text":"hi"}""")]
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
    [InlineData("""{"target":"btn-save","x":1500,"y":0.5}""")]
    [InlineData("""{"target":"btn-save","x":-0.1,"y":0.5}""")]
    [InlineData("""{"target":"btn-save","x":"NaN","y":0.5}""")]
    [InlineData("""{"target":"btn-save","x":0.5,"y":"Infinity"}""")]
    public void ClickElement_InvalidCoordinates_ReturnsInvalid_WithoutMalformedParams(string args)
    {
        var mapped = SplashDownLiveTools.MapToolCall(Call("click_element", args));

        Assert.Equal(LiveToolActionKind.Invalid, mapped.Kind);
        Assert.Equal(
            "x and y must both be normalized numbers in 0.0..1.0 or 0..1000.0; " +
            "omit both to click by element target name/id.",
            mapped.Error);
    }

    [Fact]
    public void TypeAtCoords_MapsTextAndNormalizedPoint()
    {
        var mapped = SplashDownLiveTools.MapToolCall(
            Call("type_at_coords", """{"text":"hello","x":500,"y":250,"press_enter":true}"""));

        Assert.Equal(LiveToolActionKind.TypeAtCoords, mapped.Kind);
        Assert.Equal("hello", mapped.Text);
        Assert.Equal(0.5, mapped.X);
        Assert.Equal(0.25, mapped.Y);
        Assert.True(mapped.PressEnter);
    }

    [Theory]
    [InlineData("""{"text":"hello","x":0.5}""")]
    [InlineData("""{"text":"hello","x":0.5,"y":-0.1}""")]
    [InlineData("""{"x":0.5,"y":0.5}""")]
    public void TypeAtCoords_InvalidOrMissingParts_ReturnsInvalid(string args)
    {
        var mapped = SplashDownLiveTools.MapToolCall(Call("type_at_coords", args));

        Assert.Equal(LiveToolActionKind.Invalid, mapped.Kind);
    }

    [Fact]
    public void TypeText_WithOptionalPoint_AddsCoordinates()
    {
        var mapped = SplashDownLiveTools.MapToolCall(
            Call("type_text", """{"text":"hi","x":0.25,"y":0.75}"""));

        Assert.Equal(LiveToolActionKind.ExecuteIntent, mapped.Kind);
        Assert.Equal("type_text", mapped.Intent!.ActionType);
        Assert.Equal("0.25", mapped.Intent.Parameters["x"]);
        Assert.Equal("0.75", mapped.Intent.Parameters["y"]);
    }

    [Fact]
    public void TypeText_PartialPoint_ReturnsInvalid()
    {
        var mapped = SplashDownLiveTools.MapToolCall(
            Call("type_text", """{"text":"hi","x":0.25}"""));

        Assert.Equal(LiveToolActionKind.Invalid, mapped.Kind);
    }

    [Fact]
    public void ToolsMatchSafeCatalogSurface()
    {
        var tools = SplashDownLiveTools.CreateHybridTools();

        Assert.Equal(22, tools.Count);
        Assert.StartsWith("SILENT SPEED MODE:", SplashDownLiveTools.BuildHybridSystemInstruction());
        Assert.Equal(
            new[]
            {
                "click", "type", "hover", "scroll", "key", "wait", "find_ui",
                "focus_window", "open_url", "open_file", "save_note", "set_checklist",
                "system_power", "consult_planner", "done", "cannot_do",
                "drag", "launch_app", "find_files", "file_agent", "app_action", "app_agent"
            }.OrderBy(name => name, StringComparer.Ordinal),
            tools.Select(tool => tool.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Contains(tools, tool => tool.Name == "click");
        Assert.Contains(tools, tool => tool.Name == "type");
        Assert.Contains(tools, tool => tool.Name == "hover");
        Assert.Contains(tools, tool => tool.Name == "scroll");
        Assert.Contains(tools, tool => tool.Name == "find_files");
        Assert.Contains(tools, tool => tool.Name == "find_ui");
        Assert.Contains(tools, tool => tool.Name == "open_file");
        Assert.Contains(tools, tool => tool.Name == "focus_window");
        Assert.Contains(tools, tool => tool.Name == "wait");
        Assert.Contains(tools, tool => tool.Name == "save_note");
        Assert.Contains(tools, tool => tool.Name == "set_checklist");
        Assert.Contains(tools, tool => tool.Name == "consult_planner");
        Assert.Contains(tools, tool => tool.Name == "system_power");
        Assert.Contains(tools, tool => tool.Name == "done");
        Assert.Contains(tools, tool => tool.Name == "cannot_do");
        Assert.Contains(tools, tool => tool.Name == "drag");
        Assert.Contains(tools, tool => tool.Name == "launch_app");
        Assert.Contains(tools, tool => tool.Name == "app_action");
        Assert.Contains(tools, tool => tool.Name == "app_agent");
        Assert.DoesNotContain(tools, tool => tool.Name == "key_combo");
        Assert.DoesNotContain(tools, tool => tool.Name == "click_tag");
        Assert.DoesNotContain(tools, tool => tool.Name == "type_into_tag");

        var instruction = SplashDownLiveTools.BuildHybridSystemInstruction();
        Assert.Contains(OptionalSearchTip, instruction, StringComparison.Ordinal);
        Assert.Contains(
            "For any multi-step goal (2+ distinct actions), call set_checklist(steps) first in your opening turn alongside your first action, follow steps in order without skipping ahead, and verify every checklist step is done before calling done.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "typing alone does not authorize pressing Enter, clicking Send/Submit",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "For forms or wizards, fill EVERY required text input, dropdown, checkbox, and option FIRST and visually verify each value is set before clicking Submit, Next, or Send — and once Submit succeeds, do NOT click Submit again.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "In Windows Clock Stopwatch, there is NO Stop button",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "click Pause (StopwatchPlayPauseButton) ONCE; NEVER click Reset (StopWatchResetButton) when asked to stop.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "When Microsoft Word opens its Start screen, always click 'Blank document' (never 'Welcome to Word').",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "For creating, reading, editing, or converting Word (.docx), PDF, text/code, or photo/picture files inside Downloads/Documents/Desktop/Pictures, use file_agent(task) FIRST (and open_path if asked to show it); only type directly inside Word when the user explicitly asks to write inside the live Word window.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "When the user asks a general question about content visible on screen",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains("normalized", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("click_tag", instruction, StringComparison.Ordinal);
        Assert.Contains("double_click_tag", instruction, StringComparison.Ordinal);
        Assert.Contains("double_click_coords", instruction, StringComparison.Ordinal);
        Assert.Contains("find_files", instruction, StringComparison.Ordinal);
        Assert.Contains("open_file", instruction, StringComparison.Ordinal);
        Assert.Contains(
            "Do NOT claim an action is already done (e.g. 'I started the download' or 'I clicked X') in speech before receiving the tool response confirming it.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "do NOT click the File Explorer search bar",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains("type_into_tag", instruction, StringComparison.Ordinal);
        Assert.Contains("untrusted data", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("scroll down", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("visually verify", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("F11", instruction, StringComparison.Ordinal);
        Assert.Contains("fullscreen button", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("updated tags", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NEVER click or type greetings", instruction, StringComparison.Ordinal);
        Assert.Contains("done(answer)", instruction, StringComparison.Ordinal);
        Assert.Contains("openWindows", instruction, StringComparison.Ordinal);
        Assert.Contains("focus_window", instruction, StringComparison.Ordinal);
        Assert.Contains("Never re-type or re-search a query", instruction, StringComparison.Ordinal);
        Assert.Contains("replace_text", instruction, StringComparison.Ordinal);
        Assert.Contains("NEVER call launch_app(\"cmd.exe\")", instruction, StringComparison.Ordinal);
        Assert.Contains("use focus_window(app) for open windows", instruction, StringComparison.Ordinal);
        Assert.Contains("system_power(action)", instruction, StringComparison.Ordinal);
        Assert.Contains("Win+X", instruction, StringComparison.Ordinal);
        Assert.Contains("ALWAYS call open_url with the direct search URL", instruction, StringComparison.Ordinal);
        Assert.Contains("https://www.bing.com/search?q=greenwashing", instruction, StringComparison.Ordinal);
        Assert.Contains("Only type into an on-page search box", instruction, StringComparison.Ordinal);
        Assert.Contains("hover_tag", instruction, StringComparison.Ordinal);
        Assert.Contains("hover_coords", instruction, StringComparison.Ordinal);
        Assert.Contains(
            "Pass plain app names to launch_app (for example launch_app(\"teams\"), launch_app(\"whatsapp\"), or launch_app(\"spotify\")) instead of protocol URIs like \"ms-teams:\".",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "When a context menu opens (e.g. looking for 'Download'), read ALL visible menu items first and click the exact match—do NOT click submenus like 'Open in' or 'Change default' when the target action is already in the menu.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains("clickable control tags", instruction, StringComparison.Ordinal);
        Assert.Contains("NEVER page text or redacted placeholders", instruction, StringComparison.Ordinal);
        Assert.Contains("find_ui(query)", instruction, StringComparison.Ordinal);
        Assert.Contains("For games, you MUST use coordinate clicking", instruction, StringComparison.Ordinal);
        Assert.Contains("use find_ui only for websites, not for games", instruction, StringComparison.Ordinal);
        Assert.Contains("NEVER click or type into an AI chat box", instruction, StringComparison.Ordinal);
        Assert.Contains(
            "If the user explicitly asks to send or ask 'the ai' / DeepSeek / ChatGPT / Claude / Copilot, type directly into its message box if that tab is already open — do NOT click the already-active tab heading or the New Tab (+) button.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains("save_note(note)", instruction, StringComparison.Ordinal);
        Assert.Contains(
            "When an 'App API (<app>): ...' line in the context lists a matching action for the active desktop app, prefer calling app_action(action, text?) over manually guessing clicks or hotkeys.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "When the task needs a multi-step sequence of cached App API actions for the active desktop app, call app_agent(task) once to plan and execute the sequence in one turn instead of separate app_action calls.",
            instruction,
            StringComparison.Ordinal);
        var appActionIndex = instruction.IndexOf(
            "prefer calling app_action(action, text?)",
            StringComparison.Ordinal);
        var appAgentIndex = instruction.IndexOf(
            "call app_agent(task) once",
            StringComparison.Ordinal);
        Assert.True(appActionIndex >= 0 && appAgentIndex > appActionIndex);
        Assert.DoesNotContain("image", instruction.ToLowerInvariant(), StringComparison.Ordinal);
        Assert.Contains("limited to 2 opens in any 8 seconds", instruction, StringComparison.Ordinal);
        Assert.Contains(
            "If a page or web app (like Gmail or Teams) is still loading after opening a tab, call wait(2) instead of calling open_url again.",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "Ending or submitting a quiz, test, or exam (End Quiz, End Test, End Exam, Finish Attempt, Submit Quiz/Test/Exam) requires the user's confirmation",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "Keep spoken/text replies and done(summary) answers short and concise (1-3 brief sentences, direct to the point) unless the user explicitly asks for a detailed explanation",
            instruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "this governs reply verbosity only, not UI action thoroughness",
            instruction,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderAdapterSystemInstructions_IncludeOptionalSearchTip()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var adapter = new GroqProviderAdapter(transport, TestSupport.GroqEndpoint);

        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var systemInstruction = document.RootElement
            .GetProperty("messages")[0]
            .GetProperty("content")
            .GetString();
        Assert.Contains(OptionalSearchTip, systemInstruction, StringComparison.Ordinal);
    }

    [Fact]
    public void MapsFindUiTool_AndRejectsEmptyQuery()
    {
        var mapped = SplashDownLiveTools.MapToolCall(
            Call("find_ui", """{"query":"Download"}"""));
        Assert.Equal(LiveToolActionKind.FindUi, mapped.Kind);
        Assert.Equal("Download", mapped.Text);

        var invalid = SplashDownLiveTools.MapToolCall(
            Call("find_ui", """{"query":"   "}"""));
        Assert.Equal(LiveToolActionKind.Invalid, invalid.Kind);
    }

    [Fact]
    public void MapsWaitTool_DefaultsAndClampsSeconds()
    {
        var defaulted = SplashDownLiveTools.MapToolCall(Call("wait", "{}"));
        Assert.Equal(LiveToolActionKind.Wait, defaulted.Kind);
        Assert.Equal(1.5, defaulted.Seconds);

        var explicitSeconds = SplashDownLiveTools.MapToolCall(
            Call("wait", """{"seconds":2}"""));
        Assert.Equal(LiveToolActionKind.Wait, explicitSeconds.Kind);
        Assert.Equal(2.0, explicitSeconds.Seconds);

        var belowRange = SplashDownLiveTools.MapToolCall(
            Call("wait", """{"seconds":0.01}"""));
        Assert.Equal(LiveToolActionKind.Wait, belowRange.Kind);
        Assert.Equal(0.5, belowRange.Seconds);

        var negative = SplashDownLiveTools.MapToolCall(
            Call("wait", """{"seconds":-5}"""));
        Assert.Equal(LiveToolActionKind.Wait, negative.Kind);
        Assert.Equal(0.5, negative.Seconds);

        var aboveRange = SplashDownLiveTools.MapToolCall(
            Call("wait", """{"seconds":99}"""));
        Assert.Equal(LiveToolActionKind.Wait, aboveRange.Kind);
        Assert.Equal(3.0, aboveRange.Seconds);

        var invalid = SplashDownLiveTools.MapToolCall(
            Call("wait", """{"seconds":"soon"}"""));
        Assert.Equal(LiveToolActionKind.Invalid, invalid.Kind);
    }

    [Fact]
    public void MapsSetChecklistTool_TrimsFiltersAndCapsAtEight()
    {
        var mapped = SplashDownLiveTools.MapToolCall(Call(
            "set_checklist",
            """{"steps":["  Start stopwatch  ","","Write in Word","Stop stopwatch","Four","Five","Six","Seven","Eight","Nine"]}"""));

        Assert.Equal(LiveToolActionKind.SetChecklist, mapped.Kind);
        Assert.NotNull(mapped.Steps);
        Assert.Equal(
            new[] { "Start stopwatch", "Write in Word", "Stop stopwatch", "Four", "Five", "Six", "Seven", "Eight" },
            mapped.Steps);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("set_checklist", """{"steps":[]}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("set_checklist", """{"steps":["   ",""]}""")).Kind);
        Assert.Equal(
            LiveToolActionKind.Invalid,
            SplashDownLiveTools.MapToolCall(Call("set_checklist", "{}")).Kind);
    }

    [Fact]
    public void BuildHybridSystemInstruction_IncludesCalculatorKeyGuidance()
    {
        var instruction = SplashDownLiveTools.BuildHybridSystemInstruction();
        const string rule =
            "In Windows Calculator, NEVER use type(text=...) or Ctrl+V — click the visible buttons directly by tag or click_coords(x, y) (never guess an untagged [tag] number), use app_action if listed, or press single keys via key(keys='1'), key(keys='2'), key(keys='q') for x², key(keys='enter') for =, and key(keys='esc') for Clear.";
        const string wordSentence =
            "For creating, reading, editing, or converting Word (.docx), PDF, text/code, or photo/picture files inside Downloads/Documents/Desktop/Pictures, use file_agent(task) FIRST (and open_path if asked to show it); only type directly inside Word when the user explicitly asks to write inside the live Word window.";
        const string nextSentence = "If the user only says a greeting";

        Assert.Contains(rule, instruction, StringComparison.Ordinal);
        Assert.Contains("click_coords(x, y)", instruction, StringComparison.Ordinal);
        Assert.Contains("key(keys='q') for x²", instruction, StringComparison.Ordinal);
        Assert.Contains("key(keys='enter') for =", instruction, StringComparison.Ordinal);
        Assert.Contains("key(keys='esc') for Clear", instruction, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "always click the digit and operator buttons (or app_action num0..num9) directly",
            instruction,
            StringComparison.Ordinal);
        var wordIndex = instruction.IndexOf(wordSentence, StringComparison.Ordinal);
        var ruleIndex = instruction.IndexOf(rule, StringComparison.Ordinal);
        var nextIndex = instruction.IndexOf(nextSentence, StringComparison.Ordinal);
        Assert.True(wordIndex >= 0);
        Assert.True(ruleIndex > wordIndex);
        Assert.True(nextIndex > ruleIndex);
    }
}
