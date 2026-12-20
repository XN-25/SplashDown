using SplashDown.Core.Models;

namespace SplashDown.Core.Interfaces;

public interface ICloudPlanner
{
    Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context);
}
