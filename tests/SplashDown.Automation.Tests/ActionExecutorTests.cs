using SplashDown.Core.Models;

namespace SplashDown.Automation.Tests;

public class ActionExecutorTests
{
    [Fact]
    public async Task ExecuteAsync_LaunchApp_CallsLauncherAndReturnsSuccess()
    {
        var launcher = new FakeProcessLauncher(shouldSucceed: true);
        var executor = new ActionExecutor(launcher);
        var intent = new ActionIntent
        {
            ActionType = "launch_app",
            Target = "notepad.exe"
        };

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal("notepad.exe", launcher.LastLaunchedApp);
        Assert.Equal(1, launcher.CallCount);
        Assert.Equal(ActionStatus.Success, receipt.Status);
    }

    [Fact]
    public async Task ExecuteAsync_LaunchApp_WhenLauncherReturnsFalse_ReturnsFailed()
    {
        var launcher = new FakeProcessLauncher(shouldSucceed: false);
        var executor = new ActionExecutor(launcher);
        var intent = new ActionIntent
        {
            ActionType = "launch_app",
            Target = "missing-app.exe"
        };

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal("missing-app.exe", launcher.LastLaunchedApp);
        Assert.Equal(ActionStatus.Failed, receipt.Status);
    }

    [Theory]
    [InlineData("click_element")]
    [InlineData("type_text")]
    public async Task ExecuteAsync_UiAutomationStubs_ReturnSuccessWithStubMessage(string actionType)
    {
        var launcher = new FakeProcessLauncher(shouldSucceed: true);
        var executor = new ActionExecutor(launcher);
        var intent = new ActionIntent
        {
            ActionType = actionType,
            Target = "btn-ok"
        };

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(0, launcher.CallCount);
        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Equal("UI automation stub - real OS hooks pending", receipt.Message);
    }

    [Theory]
    [InlineData("delete_file")]
    [InlineData("run_shell")]
    [InlineData("")]
    public async Task ExecuteAsync_UnsupportedActionType_ReturnsFailed(string actionType)
    {
        var launcher = new FakeProcessLauncher(shouldSucceed: true);
        var executor = new ActionExecutor(launcher);
        var intent = new ActionIntent
        {
            ActionType = actionType,
            Target = "anything"
        };

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(0, launcher.CallCount);
        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Equal("Unsupported action type", receipt.Message);
    }

    private sealed class FakeProcessLauncher(bool shouldSucceed) : IProcessLauncher
    {
        public string? LastLaunchedApp { get; private set; }
        public int CallCount { get; private set; }

        public Task<bool> LaunchAsync(string appName)
        {
            LastLaunchedApp = appName;
            CallCount++;
            return Task.FromResult(shouldSucceed);
        }
    }
}
