using AgctorSDK.Core.ProjectMemory.LifeSignals;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgctorSDK.Core.Tests.ProjectMemory;

[TestClass]
public sealed class PersonLifeSignalsReaderTests
{
    private string _root = "";

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "agctor-life-signals-" + Guid.NewGuid().ToString("N"));
        var people = Path.Combine(_root, "scenarios", "person_3", "people", "leo");
        Directory.CreateDirectory(people);
        File.WriteAllText(Path.Combine(people, "profile.md"), """
            # Leo

            ## Basic Info
            - name: Leo
            - birthday: March 12
            """);
        File.WriteAllText(Path.Combine(people, "timeline.md"), """
            # Leo Timeline

            ## Observations
            - 2020-01-15 - Had coffee and talked about school.
            """);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public void Scan_FindsUpcomingBirthday_ForScenarioWorkspace()
    {
        var signals = PersonLifeSignalsReader.Scan(_root, "person_3", new DateTime(2026, 3, 5), birthdayHorizonDays: 14);
        Assert.IsTrue(signals.Any(s => s.Kind == "birthday_upcoming" && s.EntityKey == "leo"));
    }

    [TestMethod]
    public void Scan_FlagsStaleContact_WhenTimelineIsOld()
    {
        var signals = PersonLifeSignalsReader.Scan(_root, "person_3", new DateTime(2026, 5, 17), staleContactDays: 30);
        Assert.IsTrue(signals.Any(s => s.Kind == "stale_contact" && s.EntityKey == "leo"));
    }

    [TestMethod]
    public void Scan_FindsUpcomingBirthday_ForCuratorDateOfBirthLine()
    {
        var people = Path.Combine(_root, "scenarios", "person_3", "people", "maya");
        Directory.CreateDirectory(people);
        File.WriteAllText(Path.Combine(people, "profile.md"), """
            # Maya Profile
            ## Basic Info
            Name: Maya
            Date of birth: 14th March 1988
            """);
        File.WriteAllText(Path.Combine(people, "timeline.md"), """
            # Maya Timeline
            ## Observations
            - 2026-05-01 - Checked in.
            """);

        var signals = PersonLifeSignalsReader.Scan(_root, "person_3", new DateTime(2026, 3, 10), birthdayHorizonDays: 14);
        Assert.IsTrue(signals.Any(s => s.Kind == "birthday_upcoming" && s.EntityKey == "maya" && s.DaysUntil == 4));
    }
}
