using SplashDown.Core.Models;

namespace SplashDown.Safety.Tests;

public class SafetyPolicyTests
{
    private readonly SafetyPolicy _policy = new();

    [Theory]
    [InlineData("launch_app", "format c:", "")]
    [InlineData("click_element", "DISKPART", "")]
    [InlineData("launch_app", "shutdown /s /t 0", "")]
    [InlineData("click_element", "ok", "reg delete HKLM\\Software\\Test")]
    [InlineData("type_text", "sql-box", "DROP DATABASE prod")]
    [InlineData("type_text", "terminal", "rm -rf /")]
    public void Evaluate_CatastrophicKeywords_ReturnsBlocked(string actionType, string target, string paramValue)
    {
        var intent = new ActionIntent
        {
            ActionType = actionType,
            Target = target,
            Parameters = string.IsNullOrEmpty(paramValue)
                ? new()
                : new Dictionary<string, string> { ["cmd"] = paramValue }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Blocked, result.Decision);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Theory]
    [InlineData("format", "c:", "")]
    [InlineData("launch_app", "format", "")]
    [InlineData("click_element", "FORMAT", "")]
    [InlineData("type_text", "editor", "format c:")]
    [InlineData("type_text", "editor", "format /q")]
    [InlineData("type_text", "editor", "format-volume")]
    public void Evaluate_FormatDiskCommandsAndExactTarget_ReturnBlocked(
        string actionType,
        string target,
        string paramValue)
    {
        var intent = new ActionIntent
        {
            ActionType = actionType,
            Target = target,
            Parameters = string.IsNullOrEmpty(paramValue)
                ? new()
                : new Dictionary<string, string> { ["cmd"] = paramValue }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Blocked, result.Decision);
        Assert.Contains("format", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("cbse format")]
    [InlineData("make it cbse format")]
    [InlineData("format paragraph")]
    [InlineData("formatting")]
    public void Evaluate_FormatAsOrdinaryText_ReturnsAllowed(string text)
    {
        var intent = new ActionIntent
        {
            ActionType = "type_text",
            Target = "editor",
            Parameters = new Dictionary<string, string> { ["text"] = text }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Fact]
    public void Evaluate_FormatWordInsideTargetPhrase_ReturnsAllowed()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "Format Paragraph"
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Theory]
    [InlineData("delete_file", "delete notes.txt")]
    [InlineData("click_element", "rmdir temp")]
    [InlineData("click_element", "taskkill /IM app.exe")]
    [InlineData("click_element", "regedit")]
    [InlineData("click_element", "Uninstall App")]
    [InlineData("type_text", "password field")]
    public void Evaluate_SensitiveOrDeletionKeywords_ReturnsNeedsConfirmation(string actionType, string target)
    {
        var intent = new ActionIntent
        {
            ActionType = actionType,
            Target = target
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
    }

    [Fact]
    public void Evaluate_ClickCoords_DoesNotMatchRdInsideCoords_ReturnsAllowed()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_coords",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["x"] = "0.5", ["y"] = "0.25" }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Fact]
    public void Evaluate_RdAsWholeWordInTarget_ReturnsNeedsConfirmation()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = @"rd c:\temp"
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
    }

    [Theory]
    [InlineData("word")]
    [InlineData("world")]
    [InlineData("order")]
    [InlineData("record")]
    [InlineData("model")]
    [InlineData("forward")]
    public void Evaluate_KeywordSubstringsInsideOtherWords_ReturnAllowed(string target)
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = target
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Theory]
    [InlineData("bank account")]
    [InlineData("banking app")]
    [InlineData("transfer funds")]
    public void Evaluate_BankingTerms_ReturnNeedsConfirmation(string target)
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = target
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
    }

    [Fact]
    public void Evaluate_SubmitPaymentTarget_ReturnsNeedsConfirmation()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "Submit Payment"
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
    }

    [Theory]
    [InlineData(@"C:\scripts\run.ps1")]
    [InlineData(@"setup.bat")]
    [InlineData(@"helper.CMD")]
    [InlineData(@"legacy.vbs")]
    [InlineData(@"app.exe --silent")]
    [InlineData(@"""C:\Program Files\App\tool.exe"" /q")]
    public void Evaluate_ScriptOrExeWithArgsParameter_ReturnsNeedsConfirmation(string paramValue)
    {
        var intent = new ActionIntent
        {
            ActionType = "launch_app",
            Target = "runner",
            Parameters = new Dictionary<string, string> { ["path"] = paramValue }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
    }

    [Fact]
    public void Evaluate_BlockedTakesPrecedenceOverNeedsConfirmation()
    {
        var intent = new ActionIntent
        {
            ActionType = "delete_file",
            Target = "Submit",
            Parameters = new Dictionary<string, string> { ["script"] = "format.ps1" }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Blocked, result.Decision);
    }

    [Fact]
    public void Evaluate_ResolvedTargetNameLeave_ReturnsNeedsConfirmation()
    {
        // The intent target is an opaque UIA id; only the resolved element
        // name reveals that this is the Leave button.
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "uia-12"
        };

        var result = _policy.Evaluate(intent, resolvedTargetName: "Leave");

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
        Assert.Contains("Leave", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Evaluate_ClickCoords_WhileLeaveMeetingDialogVisible_ReturnsNeedsConfirmation()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_coords",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["x"] = "0.5", ["y"] = "0.5" }
        };

        var result = _policy.Evaluate(
            intent,
            resolvedTargetName: null,
            visibleTextHints:
            [
                "Are you sure you want to leave this meeting?",
                "Leave",
                "Stay"
            ]);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
        Assert.Contains("confirmation or leave dialog", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Evaluate_ClickCoords_NoDialog_ReturnsAllowed()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_coords",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["x"] = "0.5", ["y"] = "0.5" }
        };

        var result = _policy.Evaluate(intent, resolvedTargetName: null, visibleTextHints: []);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("notes.docx")]
    [InlineData("budget.xlsx")]
    [InlineData("slides.pptx")]
    [InlineData("readme.txt")]
    [InlineData("photo.jpg")]
    [InlineData("diagram.png")]
    [InlineData("recording.mp4")]
    [InlineData("sound.mp3")]
    public void Evaluate_OpenFile_VettedDocumentImageMedia_ReturnsAllowed(string fileName)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var path = Path.Combine(documents, "nested", fileName);
        var intent = new ActionIntent
        {
            ActionType = "open_file",
            Target = path,
            Parameters = new Dictionary<string, string> { ["path"] = path }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("installer.msi")]
    [InlineData("run.bat")]
    [InlineData("helper.cmd")]
    [InlineData("script.ps1")]
    [InlineData("macro.vbs")]
    [InlineData("script.js")]
    [InlineData("screensaver.scr")]
    [InlineData("shortcut.lnk")]
    [InlineData("patch.reg")]
    [InlineData("SETUP.EXE")]
    public void Evaluate_OpenFile_ExecutableScriptOrShortcut_ReturnsNeedsConfirmation(string fileName)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var path = Path.Combine(documents, "nested", fileName);
        var intent = new ActionIntent
        {
            ActionType = "open_file",
            Target = path,
            Parameters = new Dictionary<string, string> { ["path"] = path }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
        Assert.Contains("Requires confirmation", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluate_EnterPress_WhileLeaveSiteDialogVisible_ReturnsNeedsConfirmation()
    {
        var intent = new ActionIntent
        {
            ActionType = "key_combo",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["keys"] = "enter" }
        };

        var result = _policy.Evaluate(
            intent,
            resolvedTargetName: null,
            visibleTextHints:
            [
                "Leave site?",
                "Changes you made may not be saved."
            ]);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
        Assert.Contains("confirmation or leave dialog", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("leave")]
    [InlineData("Leave meeting")]
    [InlineData("End call")]
    [InlineData("Sign out")]
    [InlineData("Discard changes")]
    public void Evaluate_ExitKeywordsInTarget_ReturnNeedsConfirmation(string target)
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = target
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
    }

    [Theory]
    [InlineData("alt+f4")]
    [InlineData("f4+alt")]
    [InlineData("ctrl+w")]
    [InlineData("control+shift+w")]
    public void Evaluate_CloseShortcut_ReturnsNeedsConfirmation(string keys)
    {
        var intent = new ActionIntent
        {
            ActionType = "key_combo",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["keys"] = keys }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
        Assert.Contains("closing a window or tab", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ctrl+t")]
    [InlineData("ctrl+c")]
    [InlineData("ctrl+shift+t")]
    public void Evaluate_NonCloseShortcut_ReturnsAllowed(string keys)
    {
        var intent = new ActionIntent
        {
            ActionType = "key_combo",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["keys"] = keys }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Theory]
    [InlineData("Close")]
    [InlineData("Close tab")]
    [InlineData("Close window")]
    [InlineData("Close Window Button")]
    [InlineData("Close call")]
    [InlineData("Close meeting")]
    public void Evaluate_ResolvedTargetNameClose_ReturnsNeedsConfirmation(string label)
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "uia-42"
        };

        var result = _policy.Evaluate(intent, resolvedTargetName: label);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
        Assert.Contains("clicking Close", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Closet")]
    [InlineData("Enclose")]
    [InlineData("Disclose")]
    public void Evaluate_ResolvedTargetNameCloseSubstrings_ReturnAllowed(string label)
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "uia-43"
        };

        var result = _policy.Evaluate(intent, resolvedTargetName: label);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Theory]
    [InlineData("launch_app", "notepad.exe")]
    [InlineData("click_element", "btn-open")]
    [InlineData("type_text", "search-box")]
    public void Evaluate_NormalLaunchOrClick_ReturnsAllowed(string actionType, string target)
    {
        var intent = new ActionIntent
        {
            ActionType = actionType,
            Target = target
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("sleep")]
    [InlineData("restart")]
    [InlineData("shutdown")]
    public void Evaluate_VettedSystemPowerAction_ReturnsNeedsConfirmation_NeverAllowed(string action)
    {
        var intent = new ActionIntent
        {
            ActionType = "system_power",
            Target = action,
            Parameters = new Dictionary<string, string> { ["action"] = action }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
        Assert.NotEqual(PolicyDecision.Allowed, result.Decision);
        Assert.Equal($"Confirm Windows action: {action}?", result.Reason);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("sleep")]
    [InlineData("restart")]
    [InlineData("shutdown")]
    public void Evaluate_SystemPowerTargetOnly_ReturnsNeedsConfirmation(string action)
    {
        var intent = new ActionIntent
        {
            ActionType = "system_power",
            Target = action
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
        Assert.Equal($"Confirm Windows action: {action}?", result.Reason);
    }

    [Theory]
    [InlineData("run_shell", "shutdown")]
    [InlineData("launch_app", "shutdown")]
    [InlineData("launch_app", "shutdown /s /t 5")]
    public void Evaluate_ShutdownKeywordOutsideSystemPower_RemainsBlocked(
        string actionType,
        string target)
    {
        var intent = new ActionIntent
        {
            ActionType = actionType,
            Target = target
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Blocked, result.Decision);
    }

    [Fact]
    public void Evaluate_SystemPowerUnknownAction_ReturnsBlocked()
    {
        var intent = new ActionIntent
        {
            ActionType = "system_power",
            Target = "hibernate"
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Blocked, result.Decision);
    }

    [Fact]
    public void Evaluate_SystemPowerExtraBlockedParameter_ReturnsBlocked()
    {
        var intent = new ActionIntent
        {
            ActionType = "system_power",
            Target = "shutdown",
            Parameters = new Dictionary<string, string>
            {
                ["action"] = "shutdown",
                ["cmd"] = "format c:"
            }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Blocked, result.Decision);
    }

    [Fact]
    public void Evaluate_SystemPowerDisagreeingTargetAndParameter_ReturnsBlocked()
    {
        var intent = new ActionIntent
        {
            ActionType = "system_power",
            Target = "shutdown",
            Parameters = new Dictionary<string, string> { ["action"] = "lock" }
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Blocked, result.Decision);
    }

    [Theory]
    [InlineData("End Quiz")]
    [InlineData("End Test")]
    [InlineData("End Exam")]
    [InlineData("Finish Quiz")]
    [InlineData("Finish Test")]
    [InlineData("Finish Attempt")]
    [InlineData("Submit Quiz")]
    [InlineData("Submit Test")]
    [InlineData("Submit Exam")]
    public void Evaluate_EndOrSubmitAssessmentLabels_ReturnNeedsConfirmation(string target)
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = target
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.NeedsConfirmation, result.Decision);
    }

    [Theory]
    [InlineData("Next question")]
    [InlineData("Question 2")]
    [InlineData("Review answers")]
    [InlineData("Attempt 1")]
    public void Evaluate_OrdinaryAssessmentNavigation_ReturnsAllowed(string target)
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = target
        };

        var result = _policy.Evaluate(intent);

        Assert.Equal(PolicyDecision.Allowed, result.Decision);
    }
}
