using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Core.Tests;

public class CoreContractsTests
{
    [Fact]
    public void Models_CanBeInstantiatedWithExpectedProperties()
    {
        var receipt = new ActionReceipt
        {
            Status = ActionStatus.Success,
            Message = "Completed",
            ElapsedMs = 42
        };

        var policyResult = new PolicyResult
        {
            Decision = PolicyDecision.Allowed,
            Reason = "Safe action"
        };

        var observation = new ScreenObservation
        {
            Status = ScreenStatus.Settled,
            ElapsedMs = 150,
            Note = "No frame changes"
        };

        var element = new UIElement
        {
            Id = "btn-submit",
            Name = "Submit",
            ControlType = "Button",
            BoundingBox = new BoundingBox { X = 12, Y = 34, Width = 120, Height = 40 }
        };

        var intent = new ActionIntent
        {
            ActionType = "Click",
            Target = element.Id,
            Parameters = new Dictionary<string, string> { ["button"] = "left" }
        };

        Assert.NotNull(receipt);
        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Equal("Completed", receipt.Message);
        Assert.Equal(42, receipt.ElapsedMs);

        Assert.NotNull(policyResult);
        Assert.Equal(PolicyDecision.Allowed, policyResult.Decision);
        Assert.Equal("Safe action", policyResult.Reason);

        Assert.NotNull(observation);
        Assert.Equal(ScreenStatus.Settled, observation.Status);
        Assert.Equal(150, observation.ElapsedMs);
        Assert.Equal("No frame changes", observation.Note);

        Assert.NotNull(element);
        Assert.Equal("btn-submit", element.Id);
        Assert.Equal("Submit", element.Name);
        Assert.Equal("Button", element.ControlType);
        Assert.Equal(12, element.BoundingBox.X);
        Assert.Equal(34, element.BoundingBox.Y);
        Assert.Equal(120, element.BoundingBox.Width);
        Assert.Equal(40, element.BoundingBox.Height);

        Assert.NotNull(intent);
        Assert.Equal("Click", intent.ActionType);
        Assert.Equal("btn-submit", intent.Target);
        Assert.Equal("left", intent.Parameters["button"]);
    }

    [Fact]
    public void Interfaces_ExistAndAreInterfaces()
    {
        Type[] interfaces =
        [
            typeof(ISettleWatcher),
            typeof(ISafetyPolicy),
            typeof(IScreenMapper),
            typeof(IActionExecutor),
            typeof(ICloudPlanner),
            typeof(ISecretStore)
        ];

        foreach (var type in interfaces)
        {
            Assert.NotNull(type);
            Assert.True(type.IsInterface);
        }
    }
}
