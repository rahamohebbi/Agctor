using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class SceneVideoLoopGuardTests
{
    [Fact]
    public void DetectPhaseLoop_BreaksOnRepeatedSamePhase_AndTwoPhaseOscillation()
    {
        var state = new SceneVideoState { Current = 0, ReviewIndex = 0 };

        // Normal progression across distinct phases never triggers loop detection
        Assert.False(SceneVideoLoop.DetectPhaseLoop(state, "plan"));
        Assert.False(SceneVideoLoop.DetectPhaseLoop(state, "plan-review"));
        Assert.False(SceneVideoLoop.DetectPhaseLoop(state, "project"));
        Assert.False(SceneVideoLoop.DetectPhaseLoop(state, "prepare"));
        Assert.False(SceneVideoLoop.DetectPhaseLoop(state, "submit"));

        // 6 consecutive executions of the exact same phase on the same clip triggers loop detection
        var stuck = new SceneVideoState { Current = 1, ReviewIndex = 0 };
        for (var i = 0; i < 5; i++)
            Assert.False(SceneVideoLoop.DetectPhaseLoop(stuck, "critic"));
        Assert.True(SceneVideoLoop.DetectPhaseLoop(stuck, "critic"));

        // 2-phase ping-pong oscillation (critic <-> visual-revise) without advancing Current triggers loop detection
        var pingPong = new SceneVideoState { Current = 0, ReviewIndex = 0 };
        var detected = false;
        for (var i = 0; i < 8; i++)
        {
            if (SceneVideoLoop.DetectPhaseLoop(pingPong, i % 2 == 0 ? "critic" : "visual-revise"))
            {
                detected = true;
                break;
            }
        }
        Assert.True(detected);

        // Advancing Current across clips never false-positives even with the same phase name
        var multiClip = new SceneVideoState { Current = 0, ReviewIndex = 0 };
        for (var clip = 0; clip < 10; clip++)
        {
            multiClip.Current = clip;
            Assert.False(SceneVideoLoop.DetectPhaseLoop(multiClip, "submit"));
        }
    }
}
