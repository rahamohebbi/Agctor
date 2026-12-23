using AgctorSDK.Core.ProjectMemory.Tools;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgctorSDK.Core.Tests.ProjectMemory;

[TestClass]
public sealed class EntityFolderBootstrapperTests
{
    [TestMethod]
    public void SlugFolderSegment_StripsNonAlphanumeric_AndLowercases()
    {
        Assert.AreEqual("nora", EntityFolderBootstrapper.SlugFolderSegment("Nora"));
        Assert.AreEqual("nora", EntityFolderBootstrapper.SlugFolderSegment("match/people/Nora/"));
        Assert.AreEqual("", EntityFolderBootstrapper.SlugFolderSegment("///"));
    }
}
