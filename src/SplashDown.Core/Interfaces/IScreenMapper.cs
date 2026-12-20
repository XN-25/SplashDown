using SplashDown.Core.Models;

namespace SplashDown.Core.Interfaces;

public interface IScreenMapper
{
    Task<List<UIElement>> GetElementsAsync();
}
