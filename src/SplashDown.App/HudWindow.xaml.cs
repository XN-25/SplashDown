using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace SplashDown.App;

public sealed partial class HudWindow : Window
{
    private const int BaseWidth = 420;
    private const int BaseHeight = 56;
    private const int BaseMargin = 12;
    private const double BaseDpi = 96.0;

    public HudWindow()
    {
        InitializeComponent();
        ConfigureWindow();
        PositionWindow();
        SetStatus("Ready", Color.FromArgb(255, 46, 204, 113));
    }

    public void SetStatus(string text, Color color)
    {
        StatusTextBlock.Text = text;
        StatusEllipse.Fill = new SolidColorBrush(color);
    }

    private void ConfigureWindow()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
    }

    private void PositionWindow()
    {
        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var scale = dpi > 0 ? dpi / BaseDpi : 1.0;

        var hudWidth = (int)Math.Round(BaseWidth * scale);
        var hudHeight = (int)Math.Round(BaseHeight * scale);
        var margin = (int)Math.Round(BaseMargin * scale);
        var x = workArea.X + margin;
        var y = workArea.Y + workArea.Height - hudHeight - margin;

        AppWindow.MoveAndResize(new RectInt32(x, y, hudWidth, hudHeight));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
