using SplashDown.Core.Models;

namespace SplashDown.Core.Interfaces;

public interface IActionExecutor
{
    Task<ActionReceipt> ExecuteAsync(ActionIntent intent);
}
