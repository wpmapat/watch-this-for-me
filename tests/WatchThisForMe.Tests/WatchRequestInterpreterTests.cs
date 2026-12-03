using System.Text.Json;
using WatchThisForMe.Core.Watches;
using WatchThisForMe.Infrastructure.Ai;

namespace WatchThisForMe.Tests;

// The rules applied to the AI's answer in Create Watch, fed hand-written answers (no AI call).
// Real-AI behaviour (does it pick /releases, does "critical" stay filtered) is checked live.
public class WatchRequestInterpreterTests
{
    [Theory]
    [InlineData("Watch the Python blog", "https://www.python.org/blogs/")]
    [InlineData("Tell me about new Node releases", "https://nodejs.org/en/blog/release")]
    public void AddressNotInTheSentence_CountsAsGuessed_EvenIfTheAiSaysItWasnt(string request, string source)
    {
        var draft = OpenAiWatchRequestInterpreter.FromJson(Answer(source, sourceGuessed: false), request);

        Assert.True(draft.SourceGuessed);
    }

    [Theory]
    [InlineData("Watch https://www.python.org/blogs/ for new posts", "https://www.python.org/blogs/")]
    [InlineData("watch python.org blogs", "https://www.python.org/blogs/")]
    [InlineData("Watch dotnet/runtime for new releases", "https://github.com/dotnet/runtime/releases")]
    [InlineData("Watch Dotnet/Runtime releases", "https://github.com/dotnet/runtime/releases")]
    public void AddressNamedInTheSentence_IsNotGuessed(string request, string source)
    {
        var draft = OpenAiWatchRequestInterpreter.FromJson(Answer(source, sourceGuessed: false), request);

        Assert.False(draft.SourceGuessed);
    }

    [Fact]
    public void AiSayingItGuessed_IsBelieved_EvenWhenTheSiteIsNamed()
    {
        // "python.org" is in the sentence, but the AI picked the page on it.
        var draft = OpenAiWatchRequestInterpreter.FromJson(
            Answer("https://www.python.org/downloads/", sourceGuessed: true), "Watch python.org for new versions");

        Assert.True(draft.SourceGuessed);
    }

    [Theory]
    [InlineData("dotnet/runtime")]
    [InlineData("")]
    [InlineData("not an address")]
    public void SomethingThatIsntAnAddress_CountsAsGuessed(string source) =>
        Assert.False(OpenAiWatchRequestInterpreter.AddressAppearsIn("Watch dotnet/runtime", source));

    [Fact]
    public void GitHubOwnerRepo_MustMatchTheRepoInTheAddress()
    {
        // A different repo on github.com isn't what the user named.
        Assert.False(OpenAiWatchRequestInterpreter.AddressAppearsIn(
            "Watch dotnet/runtime releases", "https://github.com/dotnet/aspnetcore/releases"));
    }

    [Fact]
    public void NotAWatchRequest_IsPassedThrough()
    {
        var draft = OpenAiWatchRequestInterpreter.FromJson(Answer("", sourceGuessed: true, isWatchRequest: false), "make me a sandwich");

        Assert.False(draft.IsWatchRequest);
    }

    [Theory]
    [InlineData("Watch dotnet/runtime for new releases")] // real Dec 3 AI mistake
    [InlineData("Alert me to critical vulnerabilities in the MSRC feed")] // real Dec 2 AI mistake
    [InlineData("Tell me about all breaking changes in dotnet/runtime")] // "all ... changes" but filtered
    public void EveryChange_IsOverruled_WhenTheUserDidntAskForIt(string request)
    {
        var draft = OpenAiWatchRequestInterpreter.FromJson(
            Answer("https://github.com/dotnet/runtime/releases", sourceGuessed: false, policy: "Always"), request);

        Assert.Equal(NotificationPolicy.OnlyMeaningfulChanges, draft.NotificationPolicy);
    }

    [Theory]
    [InlineData("Watch https://code.visualstudio.com/updates and tell me about any change at all")]
    [InlineData("Tell me about every update to github.com/dotnet/runtime/releases")]
    [InlineData("Notify me whenever anything changes on github.com/dotnet/runtime/releases")]
    [InlineData("I want all changes from github.com/dotnet/runtime/releases")]
    public void EveryChange_IsKept_WhenTheUserAskedForIt(string request)
    {
        var draft = OpenAiWatchRequestInterpreter.FromJson(
            Answer("https://github.com/dotnet/runtime/releases", sourceGuessed: false, policy: "Always"), request);

        Assert.Equal(NotificationPolicy.Always, draft.NotificationPolicy);
    }

    [Fact]
    public void TheRestOfTheAnswer_IsReadAsBefore()
    {
        var draft = OpenAiWatchRequestInterpreter.FromJson(
            Answer("https://github.com/dotnet/runtime/releases", sourceGuessed: false, policy: "OnlyMeaningfulChanges"),
            "Watch dotnet/runtime releases");

        Assert.True(draft.IsWatchRequest);
        Assert.Equal("https://github.com/dotnet/runtime/releases", draft.Source);
        Assert.Equal(SourceType.GitHub, draft.SourceType);
        Assert.Equal(TimeSpan.FromDays(1), draft.CheckFrequency);
        Assert.Equal(NotificationPolicy.OnlyMeaningfulChanges, draft.NotificationPolicy);
        Assert.Null(draft.InvestigationInstructions);
    }

    private static JsonElement Answer(string source, bool sourceGuessed, bool isWatchRequest = true, string policy = "OnlyMeaningfulChanges") =>
        JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            isWatchRequest,
            name = "Test watch",
            source,
            sourceGuessed,
            sourceType = "GitHub",
            checkFrequencyMinutes = 1440,
            meaningfulChangeCriteria = "New releases",
            investigationInstructions = (string?)null,
            notificationPolicy = policy,
            notificationChannel = "Email"
        })).RootElement.Clone();
}
