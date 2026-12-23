using System.Collections.Generic;
using AgctorSDK.Core.ProjectMemory.Resolution.Actors;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgctorSDK.Core.Tests.ProjectMemory.Resolution;

[TestClass]
public sealed class MentionIndexActorTests
{
    private static MentionIndexActor BuildIndex()
    {
        var entities = new[]
        {
            new MentionIndexActor.IndexedEntity
            {
                EntityKey = "maya",
                EntityPath = "/tmp/maya",
                DisplayName = "Maya",
                Aliases = new[] { "Maya Chen" }
            },
            new MentionIndexActor.IndexedEntity
            {
                EntityKey = "leo",
                EntityPath = "/tmp/leo",
                DisplayName = "Leo",
                Aliases = new List<string>()
            }
        };
        return new MentionIndexActor("midx:test", entities);
    }

    [TestMethod]
    public void Finds_Unique_Candidate_For_Rare_Name()
    {
        var idx = BuildIndex();
        var r = idx.Lookup("Maya");
        Assert.AreEqual(1, r.Candidates.Count);
        Assert.AreEqual("maya", r.Candidates[0].EntityKey);
        Assert.AreEqual(1.0, r.Candidates[0].UniquenessScore);
    }

    [TestMethod]
    public void Case_And_Diacritics_Insensitive()
    {
        var idx = BuildIndex();
        var r = idx.Lookup("MÄYÄ");
        Assert.AreEqual(1, r.Candidates.Count);
    }

    [TestMethod]
    public void Unknown_Surface_Returns_Empty()
    {
        var idx = BuildIndex();
        var r = idx.Lookup("Sarah");
        Assert.AreEqual(0, r.Candidates.Count);
    }

    [TestMethod]
    public void Collision_Spreads_Uniqueness()
    {
        var entities = new[]
        {
            new MentionIndexActor.IndexedEntity { EntityKey = "maya1", DisplayName = "Maya" },
            new MentionIndexActor.IndexedEntity { EntityKey = "maya2", DisplayName = "Maya" }
        };
        var idx = new MentionIndexActor("midx:test", entities);
        var r = idx.Lookup("Maya");
        Assert.AreEqual(2, r.Candidates.Count);
        Assert.AreEqual(0.5, r.Candidates[0].UniquenessScore);
    }
}
