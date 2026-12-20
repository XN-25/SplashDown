using Microsoft.UI.Xaml;

namespace SplashDown.App;

public partial class App : Application
{
    private HudWindow? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new HudWindow();
        _window.ShowWithoutActivation();
    }
}
