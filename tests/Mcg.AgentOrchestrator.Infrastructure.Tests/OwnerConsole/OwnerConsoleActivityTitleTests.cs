using Mcg.AgentOrchestrator.App.OwnerConsole;
using Terminal.Gui.Text;

// Parallel-safe: pure formatting with no shared state.
public sealed class OwnerConsoleActivityTitleTests
{
    [Theory]
    [InlineData(0, 0, true, 100, "ACTIVITY · outcomes · following")]
    [InlineData(0, 0, false, 100, "ACTIVITY · outcomes · inspecting")]
    [InlineData(0, 0, true, 20, "ACT… outcomes follow")]
    [InlineData(0, 0, true, 19, "AC… outcomes follow")]
    [InlineData(0, 0, false, 20, "AC… outcomes inspect")]
    [InlineData(0, 40, true, 100, "ACTIVITY · outcomes · following · 40 below")]
    [InlineData(12, 40, false, 43, "ACTIVITY outcomes inspect ^12 v40")]
    [InlineData(12, 40, true, 42, "ACTIVITY outcomes follow ^12 v40")]
    [InlineData(12, 40, false, 42, "ACTIVITY outcomes inspect ^12 v40")]
    [InlineData(12, 40, false, 24, "outcomes inspect ^12 v40")]
    [InlineData(12, 40, false, 23, "outcomes inspect ^12 v40")]
    [InlineData(12, 40, true, 10, "outcomes follow ^12 v40")]
    [InlineData(12, 40, true, 0, "ACTIVITY · outcomes · following · 12 above · 40 below")]
    [InlineData(12, 40, true, -4, "ACTIVITY · outcomes · following · 12 above · 40 below")]
    public void Title_ModeAndColumns_UsesExactLongShortOrCutForm(
        int above, int below, bool following, int columns, string expected)
    {
        var title = OwnerConsoleActivityTitle.Title(new(above, below), following, columns);
        Assert.Equal(expected, title);
        AssertTitleInvariants(title, following, columns);
    }

    [Fact]
    public void Title_AllOverflowModesAndWidths_PreservesModeCellsAndCharacterSet()
    {
        foreach (var above in new[] { 0, 1, 12 })
        foreach (var below in new[] { 0, 40 })
        foreach (var following in new[] { true, false })
        for (var columns = 1; columns <= 60; columns++)
        {
            var title = OwnerConsoleActivityTitle.Title(new(above, below), following, columns);
            AssertTitleInvariants(title, following, columns);
        }
    }

    [Theory]
    [InlineData(100, null, "ACTIVITY · outcomes · following", "ACTIVITY · all events · following")]
    [InlineData(100, "2222", "ACTIVITY · filter \"2222\" · outcomes · following", "ACTIVITY · filter \"2222\" · all events · following")]
    [InlineData(26, null, "ACTIVITY outcomes follow", "ACTIVITY all events follow")]
    [InlineData(32, "2222", "ACTIVITY /2222 outcomes follow", "ACTIVITY /2222 all events follow")]
    public void Title_NamesViewAtWideAndShortWidths(int columns, string? filter, string outcomes, string allEvents)
    {
        Assert.Equal(outcomes, OwnerConsoleActivityTitle.Title(new(0, 0), true, columns, filter));
        var switched = default(OwnerConsoleActivityView).Toggled;
        Assert.Equal(allEvents, OwnerConsoleActivityTitle.Title(new(0, 0), true, columns, filter, view: switched));
    }

    [Theory]
    [InlineData(17, "outcomes /abcdefg", "all events /abcde")]
    [InlineData(14, "outcomes /abcd", "all events /ab")]
    public void Title_ClippedFrameStillShowsViewAndFilter(int columns, string outcomes, string allEvents)
    {
        const string filter = "abcdefghijkl";
        var title = OwnerConsoleActivityTitle.Title(default, true, columns, filter);
        var switched = default(OwnerConsoleActivityView).Toggled;
        var switchedTitle = OwnerConsoleActivityTitle.Title(default, true, columns, filter, view: switched);

        // The expected visible prefixes use only single-column characters.
        Assert.Equal(outcomes, title[..columns]);
        Assert.Equal(allEvents, switchedTitle[..columns]);
    }

    private static void AssertTitleInvariants(string title, bool following, int columns)
    {
        Assert.Contains(following ? "follow" : "inspect", title);
        if (columns > 0 && title.GetColumns() > columns) Assert.StartsWith("outcomes", title);
        Assert.All(title, character =>
            Assert.True(character is >= '\u0020' and <= '\u007e' or '\u00b7' or '\u2026'));
    }
}
