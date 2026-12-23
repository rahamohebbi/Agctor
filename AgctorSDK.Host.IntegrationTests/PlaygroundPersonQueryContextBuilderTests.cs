using AgctorSDK.Host.Services.ProjectMemory;
using FluentAssertions;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class PlaygroundPersonQueryContextBuilderTests
{
    [Theory]
    [InlineData("Who is Maya?", "Maya")]
    [InlineData("who is maya?", "maya")]
    [InlineData("Tell me about Nora Smith", "Nora")]
    [InlineData("What is Maya?", "Maya")]
    public void ExtractFocusQueryFromUserMessage_heuristic(string input, string expected)
    {
        PlaygroundPersonQueryContextBuilder.ExtractFocusQueryFromUserMessage(input).Should().Be(expected);
    }

    [Fact]
    public void ExtractFocusQueryFromUserMessage_quoted()
    {
        PlaygroundPersonQueryContextBuilder.ExtractFocusQueryFromUserMessage("Who is \"Jane Doe\" here?")
            .Should().Be("Jane Doe");
    }

    [Fact]
    public void ParseStrategy_defaults_to_markdown_all()
    {
        PlaygroundPersonQueryContextBuilder.ParseStrategy(null).Should().Be("markdown_all");
    }
}
