using AgctorSDK.Core.ProjectMemory;
using AgctorSDK.Core.ProjectMemory.Coref;
using AgctorSDK.Core.ProjectMemory.Orchestration;
using FluentAssertions;
using Xunit;

namespace AgctorSDK.Core.Tests.ProjectMemory;

public sealed class FocusEntityPolicyTests
{
    [Theory]
    [InlineData("user", true)]
    [InlineData("unknown", true)]
    [InlineData("maya", false)]
    public void IsPlaceholderSlug_classifies_generic_slugs(string slug, bool expected) =>
        FocusEntityPolicy.IsPlaceholderSlug(slug).Should().Be(expected);

    [Fact]
    public void TryInferFromProjectName_matches_display_name()
    {
        var entities = new List<(string, string)> { ("maya", "Maya Chen"), ("leo", "Leo") };
        var hit = FocusEntityPolicy.TryInferFromProjectName("Maya", entities);
        hit.Should().NotBeNull();
        hit!.Value.EntityKey.Should().Be("maya");
    }

    [Fact]
    public void CoalesceActiveSubject_prefers_real_candidate_over_placeholder()
    {
        FocusEntityPolicy.CoalesceActiveSubject("user", "maya").Should().Be("maya");
        FocusEntityPolicy.CoalesceActiveSubject("leo", "maya").Should().Be("leo");
    }

    [Fact]
    public void ResolveFocusFromExtract_skips_placeholder_entity_keys()
    {
        const string json = """{"memoryIntents":[{"entityKey":"user","knowledgeType":"observation","value":"gym","confidence":0.9}]}""";
        var (slug, source) = ProjectMemoryCoreferenceCoordinator.ResolveFocusFromExtract(json, "maya");
        slug.Should().Be("maya");
        source.Should().Be("resolved");
    }

    [Fact]
    public void TryRewritePlaceholderEntityKeys_remaps_user_to_focus()
    {
        const string json = """{"memoryIntents":[{"entityKey":"user","knowledgeType":"observation","value":"gym","confidence":0.9}]}""";
        MemoryIntentJson.TryRewritePlaceholderEntityKeys(json, "maya", out var rewritten).Should().BeTrue();
        rewritten.Should().Contain("\"entityKey\":\"maya\"");
    }

    [Fact]
    public void TryMatchPrimaryEntityInMessage_prefers_earliest_name()
    {
        var entities = new List<(string, string)> { ("maya", "Maya Chen"), ("leo", "Leo") };
        var hit = FocusEntityPolicy.TryMatchPrimaryEntityInMessage("Leo is Maya's son.", entities);
        hit.Should().NotBeNull();
        hit!.Value.EntityKey.Should().Be("leo");
    }

    [Fact]
    public void ResolveFocusFromExtract_prefers_coreference_over_first_intent()
    {
        const string json =
            """{"memoryIntents":[{"entityKey":"maya","knowledgeType":"relationship","value":"mother","confidence":0.9}]}""";
        var (slug, source) = ProjectMemoryCoreferenceCoordinator.ResolveFocusFromExtract(json, "leo");
        slug.Should().Be("leo");
        source.Should().Be("resolved");
    }
}
