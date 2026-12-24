namespace SplashDown.App.Tests;

public class StartGuideFooterTests
{
    [Fact]
    public void FinalTab_HidesNext_AndPromotesFinishToPrimary()
    {
        var state = StartGuideFooterStateMachine.ForSection(
            StartGuideFooterStateMachine.FinalSection);

        Assert.True(state.IsLastTab);
        Assert.False(state.ShowNext);
        Assert.False(state.NextIsPrimary);
        Assert.True(state.FinishIsPrimary);
    }

    [Theory]
    [InlineData("welcome")]
    [InlineData("ai")]
    [InlineData("voice")]
    public void EarlierTabs_ShowNextAsPrimary_AndFinishAsSecondary(string section)
    {
        var state = StartGuideFooterStateMachine.ForSection(section);

        Assert.False(state.IsLastTab);
        Assert.True(state.ShowNext);
        Assert.True(state.NextIsPrimary);
        Assert.False(state.FinishIsPrimary);
    }
}
