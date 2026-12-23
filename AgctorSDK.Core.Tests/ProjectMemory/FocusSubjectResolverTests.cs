using System;
using System.Threading.Tasks;
using AgctorSDK.Core.ProjectMemory.Coref;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgctorSDK.Core.Tests.ProjectMemory;

[TestClass]
public sealed class FocusSubjectResolverTests
{
    [TestMethod]
    public async Task HeuristicFocus_PinsEarliestNamedEntity_WhenMultiplePeopleMentioned()
    {
        var resolver = new HeuristicFocusSubjectResolver();
        var result = await resolver.ResolveAsync(new FocusSubjectRequest
        {
            UserMessage = "Leo is Maya's son. Leo's imagination is amazing.",
            CurrentFocusEntityKey = "maya",
            KnownEntities = new[]
            {
                new KnownEntity { EntityKey = "maya", DisplayName = "Maya Chen" },
                new KnownEntity { EntityKey = "leo", DisplayName = "Leo" }
            }
        }).ConfigureAwait(false);

        Assert.AreEqual("leo", result.EntityKey);
        Assert.IsTrue(result.ChangedFromCurrent);
    }

    [TestMethod]
    public async Task HeuristicFocus_ExplicitNameOverridesStaleFocus()
    {
        var resolver = new HeuristicFocusSubjectResolver();
        var result = await resolver.ResolveAsync(new FocusSubjectRequest
        {
            UserMessage = "Maya lives in Riverton now",
            CurrentFocusEntityKey = "person1",
            KnownEntities = new[]
            {
                new KnownEntity { EntityKey = "maya", DisplayName = "Maya" }
            }
        }).ConfigureAwait(false);

        Assert.AreEqual("maya", result.EntityKey);
        Assert.IsTrue(result.ChangedFromCurrent);
    }

    [TestMethod]
    public async Task LlmFocus_PicksLeo_WhenMessageIsMainlyAboutLeo()
    {
        var llm = new ScriptedFocusLlm("{\"activeSubject\":\"leo\",\"reason\":\"grammatical subject\"}");
        var resolver = new FocusSubjectResolver(llm);
        var result = await resolver.ResolveAsync(new FocusSubjectRequest
        {
            UserMessage = "Leo is Maya's son. Leo's imagination is amazing.",
            CurrentFocusEntityKey = "maya",
            KnownEntities = new[]
            {
                new KnownEntity { EntityKey = "maya", DisplayName = "Maya Chen" },
                new KnownEntity { EntityKey = "leo", DisplayName = "Leo" }
            }
        }).ConfigureAwait(false);

        Assert.AreEqual("leo", result.EntityKey);
        Assert.AreEqual(1, llm.CallCount);
    }

    [TestMethod]
    public async Task LlmFocus_RejectsUnknownSlug()
    {
        var llm = new ScriptedFocusLlm("{\"activeSubject\":\"unknown\",\"reason\":\"bad\"}");
        var resolver = new FocusSubjectResolver(llm);
        var result = await resolver.ResolveAsync(new FocusSubjectRequest
        {
            UserMessage = "Tell me about Leo",
            CurrentFocusEntityKey = "maya",
            KnownEntities = new[]
            {
                new KnownEntity { EntityKey = "maya", DisplayName = "Maya" },
                new KnownEntity { EntityKey = "leo", DisplayName = "Leo" }
            }
        }).ConfigureAwait(false);

        Assert.AreEqual("maya", result.EntityKey);
    }

    private sealed class ScriptedFocusLlm : AgctorSDK.Core.ProjectMemory.Orchestration.IProjectMemoryLlmClient
    {
        private readonly string _response;
        public int CallCount { get; private set; }

        public ScriptedFocusLlm(string response) => _response = response;

        public Task<string> GenerateAsync(string prompt, System.Threading.CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_response);
        }
    }
}
