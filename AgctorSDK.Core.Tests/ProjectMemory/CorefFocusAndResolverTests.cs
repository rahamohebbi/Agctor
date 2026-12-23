using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgctorSDK.Core.DependencyInjection;
using AgctorSDK.Core.ProjectMemory;
using AgctorSDK.Core.ProjectMemory.Coref;
using AgctorSDK.Core.ProjectMemory.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgctorSDK.Core.Tests.ProjectMemory;

[TestClass]
public sealed class CorefFocusAndResolverTests
{
    private static string RepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    private static void CopyDir(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            var target = Path.Combine(dest, rel);
            var d = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(d)) Directory.CreateDirectory(d);
            File.Copy(file, target, overwrite: true);
        }
    }

    [TestMethod]
    public async Task FocusStore_SaveAndLoad_PersistsPerScenarioOnDisk()
    {
        var temp = Path.Combine(Path.GetTempPath(), "pm-focus-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(temp, ".agctor", "runtime"));
            var store = new ConversationFocusStore();

            var focus = new ConversationFocus
            {
                EntityKey = "maya",
                DisplayName = "Maya Chen",
                UpdatedBySessionId = "session-A",
                Source = "extracted"
            };
            await store.SaveAsync(temp, "person_1", focus).ConfigureAwait(false);

            // A brand-new store instance simulates a new browser session / Host restart loading from disk.
            var freshStore = new ConversationFocusStore();
            var loaded = await freshStore.LoadAsync(temp, "person_1").ConfigureAwait(false);
            Assert.IsNotNull(loaded);
            Assert.AreEqual("maya", loaded!.EntityKey);
            Assert.AreEqual("Maya Chen", loaded.DisplayName);

            // Different scenario must not see another scenario's focus.
            var other = await freshStore.LoadAsync(temp, "person_2").ConfigureAwait(false);
            Assert.IsNull(other, "Focus is scoped per scenario; other scenarios start with no focus.");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task LlmCorefResolver_Rewrites_PronounishMessage_UsingFocus()
    {
        var llm = new ScriptedLlm("{\"changed\":true,\"rewrittenMessage\":\"Maya likes to play basketball as well\",\"activeSubject\":\"maya\"}");
        var resolver = new LlmConversationCoreferenceResolver(llm);
        var resolution = await resolver.ResolveAsync(new CoreferenceRequest
        {
            UserMessage = "He likes to play basketball as well",
            ConversationPrefix = "User: My name is Maya and I am currently living in Harborview.\n",
            CurrentFocus = new ConversationFocus { EntityKey = "maya", DisplayName = "Maya" },
            KnownEntities = new[]
            {
                new KnownEntity { EntityKey = "maya", DisplayName = "Maya" }
            }
        }).ConfigureAwait(false);

        Assert.IsTrue(resolution.Changed);
        StringAssert.Contains(resolution.RewrittenMessage, "Maya");
        Assert.AreEqual("maya", resolution.ActiveSubjectEntityKey);
    }

    [TestMethod]
    public async Task LlmCorefResolver_DoesNotCallLlm_WhenMessageHasNoImplicitReference()
    {
        var llm = new ScriptedLlm(throwIfCalled: true);
        var resolver = new LlmConversationCoreferenceResolver(llm);
        var resolution = await resolver.ResolveAsync(new CoreferenceRequest
        {
            UserMessage = "Maya lives in Riverton now",
            ConversationPrefix = "User: hi\n",
            CurrentFocus = new ConversationFocus { EntityKey = "person1", DisplayName = "Person 1" },
            KnownEntities = new[]
            {
                new KnownEntity { EntityKey = "maya", DisplayName = "Maya" }
            }
        }).ConfigureAwait(false);

        Assert.IsFalse(resolution.Changed);
        Assert.AreEqual("person1", resolution.ActiveSubjectEntityKey,
            "Explicit naming is resolved by FocusSubjectResolver upstream; coref keeps current focus.");
        Assert.AreEqual(0, llm.CallCount);
    }

    [TestMethod]
    public async Task LlmCorefResolver_DoesNotPinSubject_WhenMultiplePeopleNamedWithoutPronouns()
    {
        var llm = new ScriptedLlm(throwIfCalled: true);
        var resolver = new LlmConversationCoreferenceResolver(llm);
        var resolution = await resolver.ResolveAsync(new CoreferenceRequest
        {
            UserMessage = "Leo is Maya's son. Leo's imagination is amazing.",
            ConversationPrefix = "",
            CurrentFocus = new ConversationFocus { EntityKey = "maya", DisplayName = "Maya" },
            KnownEntities = new[]
            {
                new KnownEntity { EntityKey = "maya", DisplayName = "Maya Chen" },
                new KnownEntity { EntityKey = "leo", DisplayName = "Leo" }
            }
        }).ConfigureAwait(false);

        Assert.IsFalse(resolution.Changed);
        Assert.AreEqual("maya", resolution.ActiveSubjectEntityKey,
            "Subject disambiguation belongs to FocusSubjectResolver, not coref rewrite.");
        Assert.AreEqual(0, llm.CallCount);
    }

    [TestMethod]
    public async Task LlmCorefResolver_RejectsResponses_WithUnknownSlug()
    {
        // The model tries to invent a brand-new slug ("leo") that is not in the whitelist.
        var llm = new ScriptedLlm("{\"changed\":true,\"rewrittenMessage\":\"leo likes basketball\",\"activeSubject\":\"leo\"}");
        var resolver = new LlmConversationCoreferenceResolver(llm);
        var resolution = await resolver.ResolveAsync(new CoreferenceRequest
        {
            UserMessage = "He likes basketball",
            ConversationPrefix = "User: prior\n",
            CurrentFocus = new ConversationFocus { EntityKey = "maya", DisplayName = "Maya" },
            KnownEntities = new[] { new KnownEntity { EntityKey = "maya", DisplayName = "Maya" } }
        }).ConfigureAwait(false);

        Assert.IsFalse(resolution.Changed,
            "Resolver must not accept rewrites that mention slugs outside the whitelist.");
        Assert.AreEqual("maya", resolution.ActiveSubjectEntityKey,
            "ActiveSubject should fall back to the previously known focus.");
    }

    [TestMethod]
    public async Task LlmCorefResolver_DoesNotCallLlm_WhenMessageTooLong()
    {
        var llm = new ScriptedLlm(throwIfCalled: true);
        var resolver = new LlmConversationCoreferenceResolver(llm);
        var longMessage = new string('a', 240);
        var resolution = await resolver.ResolveAsync(new CoreferenceRequest
        {
            UserMessage = longMessage,
            ConversationPrefix = "x",
            KnownEntities = new[] { new KnownEntity { EntityKey = "maya", DisplayName = "Maya" } }
        }).ConfigureAwait(false);

        Assert.IsFalse(resolution.Changed);
        Assert.AreEqual(0, llm.CallCount);
    }

    [TestMethod]
    public async Task PipelineRunner_SetsFocusFromExtract_AndPersistsAcrossSessions()
    {
        var src = Path.Combine(RepoRoot(), "samples", "people-project");
        var temp = Path.Combine(Path.GetTempPath(), "pm-focus-pipeline-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDir(src, temp);

            // Use heuristic resolver to keep this test deterministic; we are validating focus persistence.
            var focusJson = """{"activeSubject":"maya","reason":"self-intro"}""";
            var llmExtract = new ScriptedLlm(focusJson,
                """{"memoryIntents":[{"entityKey":"maya","knowledgeType":"profile_fact","attribute":"name","value":"Maya","confidence":1}]}""");

            var services = new ServiceCollection();
            services.AddAgctorProjectMemory();
            services.AddSingleton<IProjectMemoryLlmClient>(_ => llmExtract);
            services.AddSingleton<IProjectMemoryPipelineRunner, ProjectMemoryPipelineRunner>();
            var sp = services.BuildServiceProvider();
            var runner = sp.GetRequiredService<IProjectMemoryPipelineRunner>();

            var first = await runner.RunAsync(new ProjectMemoryPipelineRequest
            {
                ProjectRoot = temp,
                ScenarioId = "person_1",
                SessionId = "session-A",
                UserMessage = "My name is Maya and I am currently living in Harborview",
                Mode = ProjectMemoryPipelineMode.IngestOnly
            }).ConfigureAwait(false);
            Assert.IsTrue(first.Success, first.FinalText);

            // Focus file must exist with maya as the active subject so a new browser session inherits it.
            var focusFile = ConversationFocusPaths.FocusFile(temp, "person_1");
            Assert.IsTrue(File.Exists(focusFile), "Focus file should be written after extraction.");
            var focusYaml = await File.ReadAllTextAsync(focusFile).ConfigureAwait(false);
            StringAssert.Contains(focusYaml, "entityKey: maya");

            // A fresh focus-store load (independent of pipeline) must see the saved focus.
            var loaded = await new ConversationFocusStore().LoadAsync(temp, "person_1").ConfigureAwait(false);
            Assert.IsNotNull(loaded);
            Assert.AreEqual("maya", loaded!.EntityKey);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task Coordinator_RewritesPronoun_AndPersistsFocus_AcrossSessions()
    {
        // LLM ordering: focus-subject -> coref rewrite -> (extract later in persist step).
        var focusJson = "{\"activeSubject\":\"maya\",\"reason\":\"pronoun-turn\"}";
        var rewriteJson = "{\"changed\":true,\"rewrittenMessage\":\"Maya likes basketball\",\"activeSubject\":\"maya\"}";
        var extractJson =
            "{\"memoryIntents\":[{\"entityKey\":\"maya\",\"knowledgeType\":\"preference\",\"attribute\":\"sport\",\"value\":\"basketball\",\"confidence\":1}]}";
        var llm = new ScriptedLlm(focusJson, rewriteJson, extractJson);

        var src = Path.Combine(RepoRoot(), "samples", "people-project");
        var temp = Path.Combine(Path.GetTempPath(), "pm-coord-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDir(src, temp);

            // Seed focus on maya so the resolver has a target for "He".
            var seedFocus = new ConversationFocus
            {
                EntityKey = "maya",
                DisplayName = "Maya",
                UpdatedBySessionId = "session-seed",
                Source = "extracted"
            };
            await new ConversationFocusStore().SaveAsync(temp, "person_1", seedFocus).ConfigureAwait(false);

            var services = new ServiceCollection();
            services.AddAgctorProjectMemory();
            services.AddSingleton<IProjectMemoryLlmClient>(_ => llm);
            var sp = services.BuildServiceProvider();
            var coordinator = sp.GetRequiredService<IProjectMemoryCoreferenceCoordinator>();

            var result = await coordinator.PreprocessAsync(
                temp,
                scenarioId: "person_1",
                userMessage: "He likes basketball",
                conversationPrefix: "User: My name is Maya.\n",
                cancellationToken: default).ConfigureAwait(false);

            Assert.IsTrue(result.Changed, "Coordinator should hand back the resolver's rewritten message.");
            Assert.AreEqual("Maya likes basketball", result.ResolvedUserMessage);
            Assert.AreEqual("maya", result.ActiveSubjectKey);

            // Persist focus from the simulated extractor output and confirm a fresh store sees maya.
            await coordinator.PersistFocusFromExtractAsync(
                temp,
                scenarioId: "person_1",
                rawExtractorLlmText: extractJson,
                activeSubjectFromPreprocess: result.ActiveSubjectKey,
                knownEntities: result.KnownEntities,
                sessionId: "session-test",
                cancellationToken: default).ConfigureAwait(false);

            var reloaded = await new ConversationFocusStore().LoadAsync(temp, "person_1").ConfigureAwait(false);
            Assert.IsNotNull(reloaded);
            Assert.AreEqual("maya", reloaded!.EntityKey);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task Coordinator_DegradesGracefully_OnInvalidProjectRoot()
    {
        // Coordinator must never throw; even with a bogus project root it returns the original message
        // so the playground SSE flow path can fall back to running extraction unchanged.
        var llm = new ScriptedLlm(throwIfCalled: false);
        var services = new ServiceCollection();
        services.AddAgctorProjectMemory();
        services.AddSingleton<IProjectMemoryLlmClient>(_ => llm);
        var sp = services.BuildServiceProvider();
        var coordinator = sp.GetRequiredService<IProjectMemoryCoreferenceCoordinator>();

        var bogus = Path.Combine(Path.GetTempPath(), "pm-coord-missing-" + Guid.NewGuid().ToString("N"));
        var result = await coordinator.PreprocessAsync(
            bogus,
            scenarioId: "no_scope",
            userMessage: "He likes basketball",
            conversationPrefix: null,
            cancellationToken: default).ConfigureAwait(false);

        Assert.IsFalse(result.Changed);
        Assert.AreEqual("He likes basketball", result.ResolvedUserMessage);
        Assert.IsNull(result.ActiveSubjectKey);
    }

    private sealed class ScriptedLlm : IProjectMemoryLlmClient
    {
        private readonly Queue<string> _responses;
        private readonly bool _throwIfCalled;
        public int CallCount { get; private set; }

        public ScriptedLlm(params string[] responses)
        {
            _responses = new Queue<string>(responses);
            _throwIfCalled = false;
        }

        public ScriptedLlm(bool throwIfCalled)
        {
            _responses = new Queue<string>();
            _throwIfCalled = throwIfCalled;
        }

        public Task<string> GenerateAsync(string prompt, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (_throwIfCalled)
                throw new InvalidOperationException("LLM should not have been called for this scenario.");
            return Task.FromResult(_responses.Count == 0 ? "" : _responses.Dequeue());
        }
    }
}
