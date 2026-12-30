using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Screen;

namespace SplashDown.Orchestration.Tests;

public class VerificationTests
{
    private static CapturedFrame Frame(byte[] bytes)
    {
        return TestData.Frame(bytes, width: 10, height: 10);
    }

    private static UIElement Element(string id, string name, string controlType = "ControlType.CheckBox")
    {
        return new UIElement
        {
            Id = id,
            Name = name,
            ControlType = controlType,
            BoundingBox = TestData.Box()
        };
    }

    [Fact]
    public async Task Verify_SmallDiffBelowFloor_NoUia_Failure()
    {
        var before = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var afterBytes = Enumerable.Repeat((byte)0, 100).ToArray();
        afterBytes[0] = 1; // 1/100 = 1% difference, at the 5% floor
        var after = Frame(afterBytes);
        var service = new SettleVerificationService(diffThreshold: 0.05);

        var result = await service.VerifyAsync(before, after, TestData.ClickIntent());

        Assert.False(result.Success);
        Assert.Contains("No visible change", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_LargeDiff_NoUia_Success()
    {
        var before = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var after = Frame(Enumerable.Repeat((byte)1, 100).ToArray());
        var service = new SettleVerificationService(diffThreshold: 0.05);

        var result = await service.VerifyAsync(before, after, TestData.ClickIntent());

        Assert.True(result.Success);
        Assert.Contains("Screen changed", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_IncomparableFrames_IsInconclusiveNotFailure()
    {
        var before = TestData.Frame(new byte[100], width: 10, height: 10, processName: "A");
        var after = TestData.Frame(new byte[100], width: 20, height: 10, processName: "A");
        var service = new SettleVerificationService(diffThreshold: 0.01);

        var result = await service.VerifyAsync(before, after, TestData.ClickIntent());

        Assert.True(result.Success);
        Assert.Contains("unverified-inconclusive", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_UiaStateMatchesExpectedPostCondition_SuccessDespiteLargeDiff()
    {
        var beforeBytes = Enumerable.Repeat((byte)0, 100).ToArray();
        var afterBytes = Enumerable.Repeat((byte)9, 100).ToArray();
        var before = Frame(beforeBytes);
        var after = Frame(afterBytes);

        var probe = new FakeUiaStateProbe(bytes =>
        {
            if (bytes.SequenceEqual(beforeBytes))
            {
                return new[] { Element("chk-1", "Unchecked") };
            }

            return new[] { Element("chk-1", "Checked") };
        });
        var service = new SettleVerificationService(diffThreshold: 0.01, uiaStateProbe: probe);
        var intent = new ActionIntent
        {
            ActionType = "click",
            Target = "chk-1",
            Parameters = new Dictionary<string, string> { ["expectedState"] = "Checked" }
        };

        var result = await service.VerifyAsync(before, after, intent);

        Assert.True(result.Success);
        Assert.Contains("UIA post-condition matched", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_UiaTextInsertedPostCondition_SuccessDespiteLargeDiff()
    {
        var beforeBytes = Enumerable.Repeat((byte)0, 100).ToArray();
        var afterBytes = Enumerable.Repeat((byte)7, 100).ToArray();
        var before = Frame(beforeBytes);
        var after = Frame(afterBytes);

        var probe = new FakeUiaStateProbe(bytes =>
        {
            if (bytes.SequenceEqual(beforeBytes))
            {
                return new[] { Element("edit-1", string.Empty, "ControlType.Edit") };
            }

            return new[] { Element("edit-1", "hello world", "ControlType.Edit") };
        });
        var service = new SettleVerificationService(diffThreshold: 0.01, uiaStateProbe: probe);
        var intent = new ActionIntent
        {
            ActionType = "type",
            Target = "edit-1",
            Parameters = new Dictionary<string, string> { ["expectedText"] = "hello world" }
        };

        var result = await service.VerifyAsync(before, after, intent);

        Assert.True(result.Success);
        Assert.Contains("UIA post-condition matched", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hello world", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_UiaTargetChanged_SuccessDespiteLargeDiff()
    {
        var beforeBytes = Enumerable.Repeat((byte)0, 100).ToArray();
        var afterBytes = Enumerable.Repeat((byte)5, 100).ToArray();
        var before = Frame(beforeBytes);
        var after = Frame(afterBytes);

        var probe = new FakeUiaStateProbe(bytes =>
            bytes.SequenceEqual(beforeBytes)
                ? new[] { Element("toggle-1", "Off") }
                : new[] { Element("toggle-1", "On") });
        var service = new SettleVerificationService(diffThreshold: 0.01, uiaStateProbe: probe);
        var intent = new ActionIntent
        {
            ActionType = "toggle",
            Target = "toggle-1"
        };

        var result = await service.VerifyAsync(before, after, intent);

        Assert.True(result.Success);
        Assert.Contains("changed", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_UiaStateDoesNotMatch_Failure()
    {
        var beforeBytes = Enumerable.Repeat((byte)0, 100).ToArray();
        var afterBytes = Enumerable.Repeat((byte)3, 100).ToArray();
        var before = Frame(beforeBytes);
        var after = Frame(afterBytes);

        var probe = new FakeUiaStateProbe(_ => new[] { Element("chk-1", "Unchecked") });
        var service = new SettleVerificationService(diffThreshold: 0.01, uiaStateProbe: probe);
        var intent = new ActionIntent
        {
            ActionType = "click",
            Target = "chk-1",
            Parameters = new Dictionary<string, string> { ["expectedState"] = "Checked" }
        };

        var result = await service.VerifyAsync(before, after, intent);

        Assert.False(result.Success);
        Assert.Contains("did not match", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_UncheckedDoesNotFalselyMatchCheckedSubstring()
    {
        var beforeBytes = Enumerable.Repeat((byte)0, 100).ToArray();
        var afterBytes = Enumerable.Repeat((byte)3, 100).ToArray();
        var before = Frame(beforeBytes);
        var after = Frame(afterBytes);
        var probe = new FakeUiaStateProbe(_ => new[] { Element("chk-1", "Unchecked") });
        var service = new SettleVerificationService(diffThreshold: 0.01, uiaStateProbe: probe);
        var intent = new ActionIntent
        {
            ActionType = "click",
            Target = "chk-1",
            Parameters = new Dictionary<string, string> { ["expectedState"] = "Checked" }
        };

        var result = await service.VerifyAsync(before, after, intent);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task Verify_TypeAction_UsesFocusedUiaText_PrimaryOverPixelDiff()
    {
        var before = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var after = Frame(Enumerable.Repeat((byte)1, 100).ToArray());
        var intent = new ActionIntent
        {
            ActionType = "type_text",
            Target = "editor",
            Parameters = new Dictionary<string, string> { ["text"] = "hello" }
        };
        var service = new SettleVerificationService(
            diffThreshold: 0.01,
            uiaTextReader: new FakeUiaTextReader("hello world"));

        var result = await service.VerifyAsync(before, after, intent);

        Assert.True(result.Success);
        Assert.Contains("UIA text contains 'hello'", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_TypeAction_UiaTextMissingExpected_FailsWithReason()
    {
        var before = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var after = Frame(Enumerable.Repeat((byte)1, 100).ToArray());
        var intent = new ActionIntent
        {
            ActionType = "type_text",
            Target = "editor",
            Parameters = new Dictionary<string, string> { ["text"] = "hello" }
        };
        var service = new SettleVerificationService(
            diffThreshold: 0.01,
            uiaTextReader: new FakeUiaTextReader("something else"));

        var result = await service.VerifyAsync(before, after, intent);

        Assert.False(result.Success);
        Assert.Contains("did not contain 'hello'", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_TypeAction_OnlyFirstCharacterPresent_Fails()
    {
        var frame = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var intent = new ActionIntent
        {
            ActionType = "type_text",
            Target = "editor",
            Parameters = new Dictionary<string, string> { ["text"] = "visit" }
        };
        var service = new SettleVerificationService(
            uiaTextReader: new FakeUiaTextReader("v"));

        var result = await service.VerifyAsync(frame, frame, intent);

        Assert.False(result.Success);
        Assert.Contains("did not contain 'visit'", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_TypeAction_WithoutUiaText_FallsBackToPixelSemantics()
    {
        var before = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var after = Frame(Enumerable.Repeat((byte)1, 100).ToArray());
        var intent = new ActionIntent
        {
            ActionType = "type_text",
            Target = "editor",
            Parameters = new Dictionary<string, string> { ["text"] = "hello" }
        };
        var service = new SettleVerificationService(
            diffThreshold: 0.05,
            uiaTextReader: new FakeUiaTextReader(null));

        var result = await service.VerifyAsync(before, after, intent);

        Assert.True(result.Success);
        Assert.Contains("Screen changed", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_ClickAction_UsesFocusedBoundsAtClickedPoint()
    {
        var before = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var after = Frame(Enumerable.Repeat((byte)1, 100).ToArray());
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "editor",
            Parameters = new Dictionary<string, string>
            {
                ["clickedX"] = "60",
                ["clickedY"] = "35"
            }
        };
        var service = new SettleVerificationService(
            diffThreshold: 0.01,
            uiaTextReader: new FakeUiaTextReader(
                "ignored",
                new BoundingBox { X = 10, Y = 20, Width = 100, Height = 30 }));

        var result = await service.VerifyAsync(before, after, intent);

        Assert.True(result.Success);
        Assert.Contains("UIA focus matches click point 60,35", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_ClickAction_FocusOutsidePoint_NoVisibleChange_FailsWithReason()
    {
        var before = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var after = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "editor",
            Parameters = new Dictionary<string, string>
            {
                ["clickedX"] = "500",
                ["clickedY"] = "500"
            }
        };
        var service = new SettleVerificationService(
            diffThreshold: 0.01,
            uiaTextReader: new FakeUiaTextReader(
                "ignored",
                new BoundingBox { X = 10, Y = 20, Width = 100, Height = 30 }));

        var result = await service.VerifyAsync(before, after, intent);

        Assert.False(result.Success);
        Assert.Contains("did not match click point", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_ClickAction_FocusOutsidePoint_VisibleScreenChange_Succeeds()
    {
        // Ribbon tabs (ControlType.TabItem) change the screen without keeping
        // keyboard focus, so a visible pixel change must still verify.
        var before = Frame(Enumerable.Repeat((byte)0, 100).ToArray());
        var after = Frame(Enumerable.Repeat((byte)9, 100).ToArray());
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "TabHome",
            Parameters = new Dictionary<string, string>
            {
                ["clickedX"] = "84",
                ["clickedY"] = "63"
            }
        };
        var service = new SettleVerificationService(
            diffThreshold: 0.01,
            uiaTextReader: new FakeUiaTextReader(
                "ignored",
                new BoundingBox { X = 10, Y = 200, Width = 100, Height = 30 }));

        var result = await service.VerifyAsync(before, after, intent);

        Assert.True(result.Success);
        Assert.Contains("Screen changed", result.Reason, StringComparison.Ordinal);
        Assert.Contains("did not match click point", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ComputeDifferenceRatio_IdenticalIsZero_DifferentLengthsCountAsDifferent()
    {
        Assert.Equal(0d, SettleVerificationService.ComputeDifferenceRatio([1, 2, 3], [1, 2, 3]));
        Assert.Equal(0.5d, SettleVerificationService.ComputeDifferenceRatio([1, 2], [1, 2, 3, 4]), 6);
        Assert.Equal(1d, SettleVerificationService.ComputeDifferenceRatio([], [1, 2]), 6);
    }

    [Fact]
    public void ComputeDifferenceRatio_ZeroTotal_ReturnsFiniteZero()
    {
        var ratio = SettleVerificationService.ComputeDifferenceRatio([], []);

        Assert.Equal(0d, ratio);
        Assert.True(double.IsFinite(ratio));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    public void Constructor_InvalidThreshold_Throws(double threshold)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SettleVerificationService(threshold));
    }
}
