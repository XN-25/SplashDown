using System.Diagnostics;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Automation;

public class ActionExecutor : IActionExecutor
{
    private readonly IProcessLauncher _processLauncher;

    public ActionExecutor(IProcessLauncher processLauncher)
    {
        _processLauncher = processLauncher ?? throw new ArgumentNullException(nameof(processLauncher));
    }

    public async Task<ActionReceipt> ExecuteAsync(ActionIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);

        var stopwatch = Stopwatch.StartNew();

        switch (intent.ActionType)
        {
            case "launch_app":
                bool launched = await _processLauncher.LaunchAsync(intent.Target);
                stopwatch.Stop();
                return new ActionReceipt
                {
                    Status = launched ? ActionStatus.Success : ActionStatus.Failed,
                    Message = launched ? $"Launched {intent.Target}." : $"Failed to launch {intent.Target}.",
                    ElapsedMs = (int)stopwatch.ElapsedMilliseconds
                };

            case "click_element":
            case "type_text":
                stopwatch.Stop();
                return new ActionReceipt
                {
                    Status = ActionStatus.Success,
                    Message = "UI automation stub - real OS hooks pending",
                    ElapsedMs = (int)stopwatch.ElapsedMilliseconds
                };

            default:
                stopwatch.Stop();
                return new ActionReceipt
                {
                    Status = ActionStatus.Failed,
                    Message = "Unsupported action type",
                    ElapsedMs = (int)stopwatch.ElapsedMilliseconds
                };
        }
    }
}
