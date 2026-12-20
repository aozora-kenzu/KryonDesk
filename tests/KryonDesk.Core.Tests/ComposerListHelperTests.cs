using KryonDesk.Core.Agent;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ComposerListHelperTests
{
    [Theory]
    [InlineData("- first item", "- ", "- first item\n- ")]
    [InlineData("* alpha", "* ", "* alpha\n* ")]
    [InlineData("+ beta", "+ ", "+ beta\n+ ")]
    [InlineData("  - nested", "  - ", "  - nested\n  - ")]
    public void HandleShiftEnter_ContinuesUnorderedBullets(string input, string expectedSuffix, string expectedResult)
    {
        var (handled, newText, newCaret) = ComposerListHelper.HandleShiftEnter(input, input.Length);
        Assert.True(handled);
        Assert.EndsWith(expectedSuffix, newText);
        Assert.Equal(expectedResult, newText);
        Assert.Equal(newText.Length, newCaret);
    }

    [Theory]
    [InlineData("1. first", "1. first\n2. ")]
    [InlineData("9) ninth", "9) ninth\n10) ")]
    [InlineData("  3. indented", "  3. indented\n  4. ")]
    public void HandleShiftEnter_ContinuesAndIncrementsOrderedList(string input, string expected)
    {
        var (handled, newText, newCaret) = ComposerListHelper.HandleShiftEnter(input, input.Length);
        Assert.True(handled);
        Assert.Equal(expected, newText);
        Assert.Equal(newText.Length, newCaret);
    }

    [Theory]
    [InlineData("- [ ] task", "- [ ] task\n- [ ] ")]
    [InlineData("- [x] done", "- [x] done\n- [ ] ")]
    [InlineData("  * [X] done", "  * [X] done\n  * [ ] ")]
    public void HandleShiftEnter_ContinuesChecklistWithUncheckedItem(string input, string expected)
    {
        var (handled, newText, _) = ComposerListHelper.HandleShiftEnter(input, input.Length);
        Assert.True(handled);
        Assert.Equal(expected, newText);
    }

    [Theory]
    [InlineData("- ")]
    [InlineData("1. ")]
    [InlineData("- [ ] ")]
    [InlineData("  * ")]
    public void HandleShiftEnter_ExitsListOnEmptyMarker(string input)
    {
        var (handled, newText, newCaret) = ComposerListHelper.HandleShiftEnter(input, input.Length);
        Assert.True(handled);
        Assert.Equal(string.Empty, newText);
        Assert.Equal(0, newCaret);
    }

    [Fact]
    public void HandleShiftEnter_LeavesNormalTextUnhandled()
    {
        const string input = "Hello world";
        var (handled, newText, newCaret) = ComposerListHelper.HandleShiftEnter(input, input.Length);
        Assert.False(handled);
        Assert.Equal(input, newText);
        Assert.Equal(input.Length, newCaret);
    }
}
