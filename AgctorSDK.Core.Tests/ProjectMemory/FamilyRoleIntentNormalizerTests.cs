using System.Collections.Generic;
using AgctorSDK.Core.ProjectMemory;
using AgctorSDK.Core.ProjectMemory.Models;
using AgctorSDK.Core.ProjectMemory.Processing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgctorSDK.Core.Tests.ProjectMemory;

[TestClass]
public sealed class FamilyRoleIntentNormalizerTests
{
    private static EntityRecord Person(string key, string display, params string[] aliases) =>
        new()
        {
            EntityKey = key,
            EntityType = "person",
            RootPath = "/x/people/" + key,
            Metadata = new EntityMetadata
            {
                DisplayName = display,
                Aliases = aliases.Length > 0 ? new List<string>(aliases) : null
            },
            DocumentRelativePaths = new List<string>()
        };

    [TestMethod]
    public void ExtractUserMessageCorpus_PrefersSectionAfterMarker()
    {
        var raw = "System...\n---\nLatest user message:\nMaya met Nora.";
        var c = FamilyRoleIntentNormalizer.ExtractUserMessageCorpus(raw);
        StringAssert.Contains(c, "Maya met Nora");
        Assert.IsFalse(c.Contains("System"));
    }

    [TestMethod]
    public void Apply_ParentSynonym_BecomesChildOnParentEntity()
    {
        var discovered = new List<EntityRecord> { Person("nora", "Nora"), Person("maya", "Maya") };
        var intents = new List<MemoryIntent>
        {
            new()
            {
                EntityKey = "maya",
                KnowledgeType = "family_role",
                Attribute = "mother",
                Value = "Nora",
                Confidence = 0.9
            }
        };
        var notes = new List<string>();
        var corpus = "Latest user message:\nMaya's mother is Nora.";

        FamilyRoleIntentNormalizer.Apply(intents, discovered, corpus, notes);

        // Parent→child canonicalization now also emits the inverse (child→parent).
        Assert.AreEqual(2, intents.Count);
        Assert.IsTrue(intents.Exists(m =>
            m.EntityKey.Equals("nora", System.StringComparison.OrdinalIgnoreCase)
            && m.Attribute!.Equals("child", System.StringComparison.OrdinalIgnoreCase)
            && m.Value.Equals("maya", System.StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(intents.Exists(m =>
            m.EntityKey.Equals("maya", System.StringComparison.OrdinalIgnoreCase)
            && m.Attribute!.Equals("parent", System.StringComparison.OrdinalIgnoreCase)
            && m.Value.Equals("nora", System.StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void Apply_FuzzySlug_WhenCorpusContainsDisplayName()
    {
        var discovered = new List<EntityRecord> { Person("maya", "Maya"), Person("nora", "Nora") };
        var intents = new List<MemoryIntent>
        {
            new()
            {
                EntityKey = "nora",
                KnowledgeType = "family_role",
                Attribute = "child",
                Value = "maia",
                Confidence = 0.85
            }
        };
        var notes = new List<string>();
        var corpus = "Latest user message:\nPlease add Maya under Nora as a child.";

        FamilyRoleIntentNormalizer.Apply(intents, discovered, corpus, notes);

        // Child edge + auto-inverse parent edge.
        Assert.AreEqual(2, intents.Count);
        Assert.IsTrue(intents.Exists(m =>
            m.EntityKey.Equals("nora", System.StringComparison.OrdinalIgnoreCase)
            && m.Attribute!.Equals("child", System.StringComparison.OrdinalIgnoreCase)
            && m.Value.Equals("maya", System.StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(notes.Exists(n => n.Contains("fuzzy-matched", System.StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void Apply_NoFuzzy_WhenCorpusLacksCorroboratingName()
    {
        var discovered = new List<EntityRecord> { Person("maya", "Maya"), Person("nora", "Nora") };
        var intents = new List<MemoryIntent>
        {
            new()
            {
                EntityKey = "nora",
                KnowledgeType = "family_role",
                Attribute = "child",
                Value = "maia",
                Confidence = 0.85
            }
        };
        var notes = new List<string>();
        var corpus = "Latest user message:\nAdd maia under Nora.";

        FamilyRoleIntentNormalizer.Apply(intents, discovered, corpus, notes);

        Assert.AreEqual(0, intents.Count);
        StringAssert.Contains(string.Join("; ", notes), "unresolved value");
    }

    [TestMethod]
    public void Apply_Sibling_AddsInverseEdge()
    {
        var discovered = new List<EntityRecord> { Person("maya", "Maya"), Person("nora", "Nora") };
        var intents = new List<MemoryIntent>
        {
            new()
            {
                EntityKey = "maya",
                KnowledgeType = "family_role",
                Attribute = "sibling",
                Value = "nora",
                Confidence = 0.9
            }
        };
        var notes = new List<string>();
        var corpus = "Latest user message:\nMaya and Nora are siblings.";

        FamilyRoleIntentNormalizer.Apply(intents, discovered, corpus, notes);

        Assert.AreEqual(2, intents.Count);
        Assert.IsTrue(intents.Exists(m =>
            m.EntityKey.Equals("nora", System.StringComparison.OrdinalIgnoreCase)
            && m.Value.Equals("maya", System.StringComparison.OrdinalIgnoreCase)
            && m.Attribute?.Equals("sibling", System.StringComparison.OrdinalIgnoreCase) == true));
    }

    [TestMethod]
    public void Apply_NewEntitySlug_PreservedWhenNoConflictingNearNeighbor()
    {
        var discovered = new List<EntityRecord> { Person("maya", "Maya") };
        var intents = new List<MemoryIntent>
        {
            new()
            {
                EntityKey = "nora",
                KnowledgeType = "family_role",
                Attribute = "child",
                Value = "maya",
                Confidence = 0.9
            }
        };
        var notes = new List<string>();
        var corpus = "Latest user message:\nCreate Nora as Maya's parent in the graph.";

        FamilyRoleIntentNormalizer.Apply(intents, discovered, corpus, notes);

        // Child edge kept + inverse parent edge auto-added.
        Assert.AreEqual(2, intents.Count);
        Assert.IsTrue(intents.Exists(m =>
            string.Equals(m.EntityKey, "nora", System.StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Attribute, "child", System.StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Value, "maya", System.StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(intents.Exists(m =>
            string.Equals(m.EntityKey, "maya", System.StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Attribute, "parent", System.StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Value, "nora", System.StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void Apply_SonEdge_AddsInverseParentEdge()
    {
        // "maya son leo" is normalized to (maya, child, leo); we expect an auto-generated
        // (leo, parent, maya) so Leo's relationships.md also records the tie.
        var discovered = new List<EntityRecord> { Person("maya", "Maya") };
        var intents = new List<MemoryIntent>
        {
            new()
            {
                EntityKey = "maya",
                KnowledgeType = "family_role",
                Attribute = "son",
                Value = "leo",
                Confidence = 0.9
            }
        };
        var notes = new List<string>();

        FamilyRoleIntentNormalizer.Apply(intents, discovered, "Latest user message:\nI have a son called Leo.", notes);

        Assert.AreEqual(2, intents.Count, string.Join("; ", notes));
        Assert.IsTrue(intents.Exists(m =>
            m.EntityKey.Equals("maya", System.StringComparison.OrdinalIgnoreCase)
            && m.Attribute!.Equals("child", System.StringComparison.OrdinalIgnoreCase)
            && m.Value.Equals("leo", System.StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(intents.Exists(m =>
            m.EntityKey.Equals("leo", System.StringComparison.OrdinalIgnoreCase)
            && m.Attribute!.Equals("parent", System.StringComparison.OrdinalIgnoreCase)
            && m.Value.Equals("maya", System.StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void Apply_NonFamilyIntent_Unchanged()
    {
        var discovered = new List<EntityRecord> { Person("maya", "Maya") };
        var intents = new List<MemoryIntent>
        {
            new()
            {
                EntityKey = "typo-occupation",
                KnowledgeType = "occupation",
                Attribute = "",
                Value = "Engineer",
                Confidence = 0.9
            }
        };
        var notes = new List<string>();

        FamilyRoleIntentNormalizer.Apply(intents, discovered, "Latest user message:\nMaya is an engineer.", notes);

        Assert.AreEqual(1, intents.Count);
        Assert.AreEqual("typo-occupation", intents[0].EntityKey);
    }
}
