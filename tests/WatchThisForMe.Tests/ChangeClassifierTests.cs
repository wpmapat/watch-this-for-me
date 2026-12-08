using System.Text.Json;
using WatchThisForMe.Core.Observations;
using WatchThisForMe.Infrastructure.Ai;
using Xunit;

namespace WatchThisForMe.Tests;

// How the quick classifier's answer is read: "can't tell from the diff" must reach the
// investigation (live, VS Code's link-only release notes hid a security update).
public class ChangeClassifierTests
{
    private static ChangeClassification Read(bool meaningful, string category, bool? needsCloserLook, string diff = "+ some change")
    {
        var json = new Dictionary<string, object> { ["meaningful"] = meaningful, ["category"] = category, ["confidence"] = 0.6, ["summary"] = "s" };
        if (needsCloserLook is { } flag)
        {
            json["needsCloserLook"] = flag;
        }

        return OpenAiChangeClassifier.FromJson(JsonDocument.Parse(JsonSerializer.Serialize(json)).RootElement, diff);
    }

    [Fact]
    public void CantTell_GoesOnToTheInvestigation()
    {
        var result = Read(meaningful: false, "new_release", needsCloserLook: true);

        Assert.True(result.Meaningful);
        Assert.Equal(ChangeCategories.NeedsCloserLook, result.Category);
    }

    [Fact]
    public void ErrorPage_StaysAnErrorPage_EvenIfUnsure()
    {
        var result = Read(meaningful: false, ChangeCategories.PageUnavailable, needsCloserLook: true, VsCodeDiff);

        Assert.False(result.Meaningful);
        Assert.Equal(ChangeCategories.PageUnavailable, result.Category);
    }

    [Theory]
    [InlineData(true, "security_fix", true)]   // already meaningful: keeps its own category
    [InlineData(false, "unrelated", false)]    // sure it doesn't matter
    [InlineData(true, "security_fix", null)]   // answer without the field
    public void OtherAnswers_AreKeptAsTheyAre(bool meaningful, string category, bool? needsCloserLook)
    {
        var result = Read(meaningful, category, needsCloserLook);

        Assert.Equal(meaningful, result.Meaningful);
        Assert.Equal(category, result.Category);
    }

    // ---- The rule in code: a new version whose details are only a link ----

    // Trimmed from the real VS Code diff of 2026-12-08.
    private static readonly string VsCodeDiff = string.Join('\n',
        "+ 1.149.1 Latest",
        "+ bhavyaus released this 08 Dec 18:25",
        "+ 1.149.1",
        "+ b26542a",
        "+ https://code.visualstudio.com/updates/v1_149",
        "+ Assets 2",
        "- 1.149.0 Latest");

    [Fact]
    public void VersionWithOnlyALink_GoesOnToTheInvestigation_EvenIfTheAiSaysNo()
    {
        var result = Read(meaningful: false, "unrelated", needsCloserLook: false, VsCodeDiff);

        Assert.True(result.Meaningful);
        Assert.Equal(ChangeCategories.NeedsCloserLook, result.Category);
    }

    [Theory]
    [InlineData("+ v2.8.0 released - see https://example.dev/changelog/2.8")] // link inside a sentence
    [InlineData("+ v2.8.0|+ Fixed a typo in the README.")]                   // version, no link
    [InlineData("+ https://example.dev/blog/welcome|+ Welcome to our blog")] // link, no version
    [InlineData("- 1.149.0|- https://code.visualstudio.com/updates/v1_148")] // removed, not added
    public void OtherDiffs_AreNotSentByTheRule(string lines)
    {
        Assert.False(OpenAiChangeClassifier.OnlyLinksToItsDetails(lines.Replace('|', '\n')));
    }
}
