using WatchThisForMe.Infrastructure.Diffing;
using Xunit;

namespace WatchThisForMe.Tests;

public class TextDifferTests
{
    [Fact]
    public void Summarize_ReturnsEmpty_WhenTextIsIdentical()
    {
        var result = TextDiffer.Summarize("The API supports authentication using X.", "The API supports authentication using X.");

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void Summarize_ShowsOnlyTheChangedLine()
    {
        var before = "Line one.\nLine two.\nLine three.";
        var after = "Line one.\nLine two updated.\nLine three.";

        var result = TextDiffer.Summarize(before, after);

        Assert.Contains("- Line two.", result);
        Assert.Contains("+ Line two updated.", result);
        Assert.DoesNotContain("Line one.", result);
        Assert.DoesNotContain("Line three.", result);
    }

    // The fake site's redesign (Scenario 8): same releases, each now on one table row. The AI read
    // "+ v1.1 Faster startup..." as a new release in 5 of 5 runs.
    [Fact]
    public void Summarize_LeavesOutTextThatIsOnlySplitIntoLinesDifferently()
    {
        var before = "Product release notes\nv1.1\nFaster startup and a new settings page.\nv1.0\nInitial release with core features.";
        var after = "Home Docs Blog\nWhat's new\nVersion Highlights\nv1.1 Faster startup and a new settings page.\nv1.0 Initial release with core features.\nPrivacy - Terms";

        var result = TextDiffer.Summarize(before, after);

        Assert.DoesNotContain("v1.1", result);
        Assert.DoesNotContain("v1.0", result);
        Assert.Contains("+ What's new", result);
        Assert.Contains("- Product release notes", result);
        Assert.Contains("only how it is split into lines changed", result);
    }

    [Fact]
    public void Summarize_KeepsANewReleaseAddedDuringARedesign()
    {
        var before = "Release notes\nv1.1\nFaster startup and a new settings page.";
        var after = "What's new\nv1.2 Security fix for a token leak.\nv1.1 Faster startup and a new settings page.";

        var result = TextDiffer.Summarize(before, after);

        Assert.Contains("+ v1.2 Security fix for a token leak.", result);
        Assert.DoesNotContain("v1.1", result);
    }

    [Fact]
    public void Summarize_IsEmpty_WhenOnlyLineBreaksChanged()
    {
        var before = "v1.1\nFaster startup and a new settings page.";
        var after = "v1.1 Faster startup and a new settings page.";

        Assert.Equal(string.Empty, TextDiffer.Summarize(before, after));
    }

    // Short words repeat by coincidence: two components swapping states is a real change.
    [Fact]
    public void Summarize_KeepsShortLinesThatOnlyShareAFewWords()
    {
        var before = "API Operational\nWeb Degraded";
        var after = "API Degraded\nWeb Operational";

        var result = TextDiffer.Summarize(before, after);

        Assert.Contains("- API Operational", result);
        Assert.Contains("+ API Degraded", result);
        Assert.DoesNotContain("left out", result);
    }

    // Real OpenAI docs page: the nav menu is shown twice and gained "Training". Each removed copy's
    // words all still exist in order, but only by joining up with the neighbouring copy.
    [Fact]
    public void Summarize_KeepsALineWhoseWordsOnlyMatchAcrossNeighbouringLines()
    {
        var nav = "Overview Models Agents Tools Audio Production API reference";
        var newNav = "Overview Models Agents Tools Audio Production Training API reference";

        var result = TextDiffer.Summarize($"{nav}\nMiddle\n{nav}", $"{newNav}\nMiddle\n{newNav}");

        var lines = result.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Assert.Equal(2, lines.Count(l => l == $"- {nav}"));
        Assert.Equal(2, lines.Count(l => l == $"+ {newNav}"));
    }

    // Real "MyLib" watch: a sentence appended to an old line. Hiding the old line would make the whole
    // line - old release name included - look new; both stay, so the AI sees exactly what was added.
    [Fact]
    public void Summarize_KeepsTheOldLine_WhenTextWasAppendedToIt()
    {
        var before = "MyLib 2.0 Release Notes Performance improvements across the board.";
        var after = before + " BREAKING CHANGE: Task.WhenAll now throws AggregateException.";

        var result = TextDiffer.Summarize(before, after);

        Assert.Contains($"- {before}", result);
        Assert.Contains($"+ {after}", result);
        Assert.DoesNotContain("left out", result);
    }

    [Fact]
    public void Summarize_KeepsALineWithOneChangedWord()
    {
        var result = TextDiffer.Summarize(
            "v1.1\nFaster startup and a new settings page.",
            "v1.1 Faster start-up and a new settings page.");

        Assert.Contains("+ v1.1 Faster start-up and a new settings page.", result);
    }

    [Fact]
    public void Summarize_TruncatesVeryLargeDiffs()
    {
        var before = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"line {i}"));
        var after = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"line {i} changed"));

        var result = TextDiffer.Summarize(before, after);

        Assert.Contains("more changed lines omitted", result);
    }
}
