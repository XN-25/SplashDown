namespace SplashDown.App.Tests;

public class HudTopCenterLayoutTests
{
    [Theory]
    [InlineData(0, 1920, 500, 710)]
    [InlineData(100, 1000, 400, 400)]
    [InlineData(0, 1920, 1600, 160)]
    [InlineData(0, 1920, 1920, 0)]
    public void ComputeTopCenterOrigin_CentersHorizontallyWithinWorkArea(
        int workAreaX,
        int workAreaWidth,
        double logicalWidth,
        int expectedX)
    {
        var placement = HudOutcome.ComputeTopCenterOrigin(
            workAreaX,
            workAreaY: 0,
            workAreaWidth,
            workAreaHeight: 1040,
            logicalWidth,
            logicalHeight: 46,
            scale: 1.0);

        Assert.Equal(expectedX, placement.X);
        Assert.Equal((int)Math.Ceiling(logicalWidth), placement.Width);
        Assert.Equal(46, placement.Height);
    }

    [Fact]
    public void ComputeTopCenterOrigin_AnchorsFlushToWorkAreaTopWithoutInset()
    {
        var placement = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 0,
            workAreaY: 40,
            workAreaWidth: 1920,
            workAreaHeight: 1000,
            logicalWidth: 500,
            logicalHeight: 46,
            scale: 1.0);

        Assert.Equal(40, placement.Y);
    }

    [Theory]
    [InlineData(8, 0, -8)]
    [InlineData(8, 40, 32)]
    [InlineData(16, 40, 24)]
    [InlineData(0, 40, 40)]
    public void ComputeTopCenterOrigin_CompensatesTopShadowInset(
        int topShadowInsetPx,
        int workAreaY,
        int expectedY)
    {
        var placement = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 0,
            workAreaY,
            workAreaWidth: 1920,
            workAreaHeight: 1000,
            logicalWidth: 500,
            logicalHeight: 46,
            scale: 1.0,
            topShadowInsetPx);

        Assert.Equal(expectedY, placement.Y);
    }

    [Theory]
    [InlineData(1.0, 500, 46, 1670, 500, 46)]
    [InlineData(1.25, 400, 40, 1670, 500, 50)]
    [InlineData(1.5, 400, 40, 1620, 600, 60)]
    [InlineData(2.0, 500, 46, 1420, 1000, 92)]
    public void ComputeTopCenterOrigin_ScalesWithDpi(
        double scale,
        double logicalWidth,
        double logicalHeight,
        int expectedX,
        int expectedWidth,
        int expectedHeight)
    {
        var placement = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidth: 3840,
            workAreaHeight: 2160,
            logicalWidth,
            logicalHeight,
            scale);

        Assert.Equal(expectedX, placement.X);
        Assert.Equal(0, placement.Y);
        Assert.Equal(expectedWidth, placement.Width);
        Assert.Equal(expectedHeight, placement.Height);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ComputeTopCenterOrigin_InvalidScaleFallsBackToOne(double scale)
    {
        var placement = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidth: 1920,
            workAreaHeight: 1080,
            logicalWidth: 500,
            logicalHeight: 46,
            scale);

        Assert.Equal(710, placement.X);
        Assert.Equal(0, placement.Y);
        Assert.Equal(500, placement.Width);
        Assert.Equal(46, placement.Height);
    }

    [Fact]
    public void ComputeTopCenterOrigin_ClampsHeightAgainstWorkAreaSoDownwardGrowthStaysOnScreen()
    {
        var shortScreen = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidth: 1920,
            workAreaHeight: 600,
            logicalWidth: 500,
            logicalHeight: 900,
            scale: 1.0);

        Assert.Equal(600, shortScreen.Height);
        Assert.Equal(0, shortScreen.Y);

        var highDpi = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidth: 3840,
            workAreaHeight: 2160,
            logicalWidth: 500,
            logicalHeight: 1200,
            scale: 2.0);

        Assert.Equal(2160, highDpi.Height);
        Assert.Equal(0, highDpi.Y);
    }

    [Fact]
    public void ComputeTopCenterOrigin_ClampsWidthAndSanitizesInvalidSizes()
    {
        var overflow = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 10,
            workAreaY: 0,
            workAreaWidth: 1920,
            workAreaHeight: 1080,
            logicalWidth: 5000,
            logicalHeight: 46,
            scale: 1.0);

        Assert.Equal(10, overflow.X);
        Assert.Equal(1920, overflow.Width);

        var invalid = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 10,
            workAreaY: 0,
            workAreaWidth: 1920,
            workAreaHeight: 1080,
            logicalWidth: double.NaN,
            logicalHeight: -50,
            scale: 1.0);

        Assert.Equal(1, invalid.Width);
        Assert.Equal(1, invalid.Height);
        Assert.Equal(10 + ((1920 - 1) / 2), invalid.X);
    }

    [Fact]
    public void ComputeTopCenterOrigin_NegativeShadowInsetDoesNotShiftOffTop()
    {
        var placement = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidth: 1920,
            workAreaHeight: 1080,
            logicalWidth: 500,
            logicalHeight: 46,
            scale: 1.0,
            topShadowInsetPx: -12);

        Assert.Equal(0, placement.Y);
    }
    [Fact]
    public void ComputeTopCenterOrigin_ZeroInsetIsExactlyFlushWithWorkAreaTop()
    {
        var placement = HudOutcome.ComputeTopCenterOrigin(
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidth: 1920,
            workAreaHeight: 1040,
            logicalWidth: 500,
            logicalHeight: 46,
            scale: 1.0,
            topShadowInsetPx: 0);

        Assert.Equal(0, placement.Y);
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(0, 3, 0, -3)]
    [InlineData(0, 2, -2, -4)]
    [InlineData(40, 43, 40, 37)]
    public void ComputeTopCorrectedOuterY_LandsClientTopOnDesiredY(
        int desiredClientTopPx,
        int actualClientTopPx,
        int currentOuterY,
        int expectedOuterY)
    {
        var corrected = HudOutcome.ComputeTopCorrectedOuterY(
            desiredClientTopPx,
            actualClientTopPx,
            currentOuterY);

        Assert.Equal(expectedOuterY, corrected);
        Assert.Equal(
            desiredClientTopPx,
            actualClientTopPx + (corrected - currentOuterY));
    }
}
