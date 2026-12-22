namespace SplashDown.Screen.Tests;

public class WindowsOcrProcessorTests
{
    [Fact]
    public async Task ProcessAsync_NullOrEmptyBytes_ReturnsEmptyList()
    {
        var processor = new WindowsOcrProcessor();

        Assert.Empty(await processor.ProcessAsync(null!));
        Assert.Empty(await processor.ProcessAsync(Array.Empty<byte>()));
    }

    [Fact]
    public async Task ProcessAsync_InvalidBytes_ReturnsEmptyListWithoutThrowing()
    {
        var processor = new WindowsOcrProcessor();

        var results = await processor.ProcessAsync([0x00, 0x01, 0x02, 0x03, 0x04, 0x05]);

        Assert.NotNull(results);
        Assert.Empty(results);
    }
}
