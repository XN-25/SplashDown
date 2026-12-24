namespace SplashDown.App.Tests;

public class AiCursorOverlayTests
{
    [Fact]
    public void WndClassExStructSize_MatchesNativeLayout()
    {
        Assert.Equal(IntPtr.Size == 8 ? 80 : 48, AiCursorOverlay.WndClassExStructSize);
    }

    [Fact]
    public void SuppressForCapture_IsRefCountedAndIdempotent()
    {
        using var overlay = new AiCursorOverlay(enableNativeWindow: false);

        Assert.Equal(0, overlay.SuppressionDepth);

        var first = overlay.SuppressForCapture();
        Assert.Equal(1, overlay.SuppressionDepth);

        var second = overlay.SuppressForCapture();
        Assert.Equal(2, overlay.SuppressionDepth);

        first.Dispose();
        Assert.Equal(1, overlay.SuppressionDepth);

        // Disposing a scope more than once must not decrement past one scope.
        first.Dispose();
        Assert.Equal(1, overlay.SuppressionDepth);

        second.Dispose();
        Assert.Equal(0, overlay.SuppressionDepth);

        second.Dispose();
        Assert.Equal(0, overlay.SuppressionDepth);
    }

    [Fact]
    public void SuppressForCapture_AfterDispose_IsSafeNoOp()
    {
        var overlay = new AiCursorOverlay(enableNativeWindow: false);
        overlay.Dispose();

        var token = overlay.SuppressForCapture();
        Assert.Equal(0, overlay.SuppressionDepth);
        token.Dispose();
        Assert.Equal(0, overlay.SuppressionDepth);
    }

    [Fact]
    public async Task ShowActionHideSuppressAndDispose_ConcurrentCallsNeverThrow()
    {
        var overlay = new AiCursorOverlay(enableNativeWindow: false);
        var kinds = new[] { "click", "scroll", "drag" };
        var tasks = new List<Task>();

        for (var worker = 0; worker < 8; worker++)
        {
            var workerIndex = worker;
            tasks.Add(Task.Run(() =>
            {
                for (var i = 0; i < 60; i++)
                {
                    var kind = kinds[(workerIndex + i) % kinds.Length];
                    overlay.ShowAction(100 + workerIndex, 200 + i, kind);

                    using (overlay.SuppressForCapture())
                    {
                        if ((i % 5) == 0)
                        {
                            overlay.Hide();
                        }
                    }

                    if ((i % 11) == 0)
                    {
                        overlay.Hide();
                    }
                }
            }));
        }

        for (var disposer = 0; disposer < 3; disposer++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (var i = 0; i < 20; i++)
                {
                    var scope = overlay.SuppressForCapture();
                    scope.Dispose();
                    overlay.Hide();
                }

                overlay.Dispose();
            }));
        }

        await Task.WhenAll(tasks);

        // Every public entry point stays safe after disposal.
        overlay.ShowAction(10, 20, "click");
        overlay.Hide();
        overlay.SuppressForCapture().Dispose();
        overlay.Dispose();
    }
}
