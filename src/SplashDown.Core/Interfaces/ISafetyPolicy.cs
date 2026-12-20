using SplashDown.Core.Models;

namespace SplashDown.Core.Interfaces;

public interface ISafetyPolicy
{
    PolicyResult Evaluate(ActionIntent intent);
}
