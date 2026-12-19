using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;
namespace AgctorSDK.Host.IntegrationTests;
public sealed class SceneNativeSpeechTests
{
    [Theory]
    [InlineData("en", "English")]
    [InlineData("fa", "Persian")]
    [InlineData("es", "Spanish")]
    public void Explicit_speech_uses_H3_tags_without_touching_signs_or_words(string code,string name)
    {
        var original="The sign reads \"Welcome\". A woman (S1) says: \"Hello, my friend!\"";
        var formatted=SceneNativeSpeech.Format(original,code);
        Assert.Contains("sign reads \"Welcome\"",formatted);
        Assert.Contains("<d>["+name+"] Hello, my friend!</d>",formatted);
        Assert.Equal("Hello, my friend!",Assert.Single(SceneNativeSpeech.Lines(formatted)));
        Assert.Equal(formatted,SceneNativeSpeech.Format(formatted,code));
    }
    [Fact]
    public void Tag_instructions_do_not_become_speech_or_mask_the_first_language()
    {
        const string notes = "Speak only the exact dialogue enclosed in <d> tags.\n";
        string[] shots = [
            "<d>[English] Did my scarf just chirp?</d>\n<d>[English] Oh. Hello, you.</d>",
            "<d>[English] Is that your family?</d>\n<d>[English] Last night, that was me.</d>\n<d>[English] Hoping someone would hear.</d>",
            "<d>[English] I hear you.</d>\n<d>[English] Try it with me.</d>\n<d>[English] Hey, city. Pass it on.</d>",
            "No speech.",
            "<d>[English] Go on. I'll be okay.</d>",
            "<d>[English] You remembered.</d>\n<d>[English] Cynelo. Keep the story going.</d>"
        ];
        var prompt = notes + new string('x', 2800) + "\n" + string.Join("\n", shots);
        var lines = SceneNativeSpeech.Lines(prompt);
        Assert.Equal(11, lines.Count);
        Assert.Equal("Did my scarf just chirp?", lines[0]);
        Assert.Null(SceneNativeSpeech.PlanConcern(prompt, "", shots, [10,10,10,10,10,10], "en"));
        Assert.NotNull(SceneNativeSpeech.PlanConcern(prompt, "", shots.Skip(1).ToArray(), [10,10,10,10,10], "en"));
        Assert.NotNull(SceneNativeSpeech.PlanConcern("", "", [notes + "<d>[French] Bonjour.</d>"], [10], "en"));
        Assert.Equal("One\nline.", Assert.Single(SceneNativeSpeech.Lines("<d> [broken <d>[English] One\nline.</d>")));
        Assert.Empty(SceneNativeSpeech.Lines(notes));
    }

    [Fact]
    public void A_written_sign_is_not_spoken_dialogue()
    {
        var text="The sign says: \"Welcome home.\"";
        Assert.Equal(text,SceneNativeSpeech.Format(text,"en"));
        Assert.Empty(SceneNativeSpeech.Lines(text));
    }
    [Fact]
    public void Conflicting_language_is_clarified_before_a_render()
    {
        Assert.NotNull(SceneNativeSpeech.PlanConcern("","",["She says: <d>[Spanish] Hola.</d>"],[15],"en"));
    }
    [Fact]
    public void Existing_tags_preserve_punctuation_inner_quotes_and_order()
    {
        var prompt="A (S1) says: <d>[English] She says \"hello\".</d> B (S2) replies: “Welcome home.”";
        var formatted=SceneNativeSpeech.Format(prompt,"en");
        Assert.Contains("<d>[English] She says \"hello\".</d>",formatted);
        Assert.Equal(new[]{"She says \"hello\".","Welcome home."},SceneNativeSpeech.Lines(formatted));
    }
    [Theory]
    [InlineData("none")][InlineData("unknown")][InlineData("auto")]
    public void Does_not_guess_language_or_create_speech_for_silent_clips(string language) =>
        Assert.Equal("She says: \"Hello.\"",SceneNativeSpeech.Format("She says: \"Hello.\"",language));
    [Theory]
    [InlineData("Do not leave.","Do leave.",false)]
    [InlineData("I am 18.","I am 80.",false)]
    [InlineData("Hello, my friend!","hello my friend",true)]
    [InlineData("Don't leave.","Don’t leave!",true)]
    [InlineData("Hello.","Hello. Hello.",false)]
    public void Checks_actual_words_not_only_language(string expected,string heard,bool result) =>
        Assert.Equal(result,SceneNativeSpeech.Matches(expected,heard));
    [Fact]
    public void Planner_cannot_rewrite_quoted_script_or_overload_short_clip()
    {
        Assert.NotNull(SceneNativeSpeech.PlanConcern("She says: \"Do not go.\"","",["She says: \"Go.\""],[15],"en"));
        Assert.Null(SceneNativeSpeech.PlanConcern("She says: \"Do not go.\"","",["She says: <d>[English] Do not go.</d>"],[15],"en"));
        Assert.NotNull(SceneNativeSpeech.PlanConcern("","",["She says: \"These words need more room than a single second allows.\""],[2],"en"));
    }
    [Fact]
    public void Old_requests_and_dedicated_narration_are_not_rewritten()
    {
        var clip=new SceneVideoClip {Prompt="She says: \"Hello.\"",VideoPrompt="SHOT ACTION\nShe says: \"Hello.\"\nCONTINUITY"};
        var state=new SceneVideoState {Input=new("request","workspace","Story"),ExpectedSpeechLanguage="en"};
        Assert.Equal(clip.VideoPrompt,SceneNativeSpeech.RenderPrompt(state,clip));
        clip.NativeSpeechVersion=1;
        Assert.Contains("<d>[English] Hello.</d>",SceneNativeSpeech.RenderPrompt(state,clip));
        state.Input=state.Input with {NarrationMode="dedicated"};
        Assert.Equal(clip.VideoPrompt,SceneNativeSpeech.RenderPrompt(state,clip));
    }
    [Fact]
    public void Explicit_correction_removes_old_dialogue_and_preserves_scene()
    {
        var clip=new SceneVideoClip {Prompt="In the forest she says: \"Walk away.\"",VideoPrompt="SHOT ACTION\nIn the forest she says: \"Walk away.\"\nEND",NativeSpeechVersion=1,SpeechInstruction="She says: \"Stay here.\""};
        var state=new SceneVideoState {Input=new("r","w","Story"),ExpectedSpeechLanguage="en"};
        var prompt=SceneNativeSpeech.RenderPrompt(state,clip);
        Assert.Contains("In the forest",prompt); Assert.DoesNotContain("Walk away.",prompt);
        Assert.Contains("<d>[English] Stay here.</d>",prompt);
        Assert.Equal("Stay here.",SceneNativeSpeech.Expected(clip));
        Assert.True(("All human speech must be intelligible English. Do not invent extra dialogue. "+SceneNativeSpeech.Direction+" Creator's audio correction: "+new string('x',2000)).Length<=2400);
    }

    [Fact]
    public void No_spoken_dialogue_with_style_only_voiceover_notes_does_not_request_speech()
    {
        const string bread2DoorPrompt = """
            Create a 60-second Bread2Door promo for independent bakery owners in Orange County.
            0-5 seconds: Track back slowly as Baker rolls the rack out.
            Use warm natural light, restrained color, and steady camera movement.
            Keep the voiceover clear and centered. Run one continuous music bed after the opening,
            with ambience low under the narration and brief sound details in the pauses.
            Use no spoken dialogue in the scenes. Caption the full narration.
            """;

        Assert.False(SceneNativeSpeech.HasExplicitSpokenLines(bread2DoorPrompt));
        Assert.False(SceneNativeSpeech.RequestsSpeech(bread2DoorPrompt));
    }

    [Fact]
    public void Explicit_quoted_narration_still_requests_speech_even_with_no_onscreen_dialogue()
    {
        const string prompt = "Use no spoken dialogue in the scenes. Narration: \"Fresh sourdough baked before dawn.\"";
        Assert.True(SceneNativeSpeech.HasExplicitSpokenLines(prompt));
        Assert.True(SceneNativeSpeech.RequestsSpeech(prompt));
    }

    [Fact]
    public async Task Ai_fix_planner_removes_unwanted_speech_and_updates_clip_script_cleanly()
    {
        var dir = Path.Combine(Path.GetTempPath(), "agctor-aifix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new AgctorSDK.Core.SceneMemory.SqliteSceneMemoryStore(Path.Combine(dir, "scene.db"));
            var ws = await store.CreateAsync("Bread2Door");
            var rev = AgctorSDK.Core.SceneMemory.ScenePromptReducer.Revision(ws);
            var preview = new AgctorSDK.Core.SceneMemory.ScenePromptPreview(
                "shot-1", rev, "Baker rolls sourdough rack out.", "Clip 1", "test",
                new([], [], [], []), DurationSeconds: 15);
            ws = await store.ApplyPromptAsync(ws.Id, preview);
            var rev2 = AgctorSDK.Core.SceneMemory.ScenePromptReducer.Revision(ws);

            // UpdateShotPromptAsync updates saved prompt text after revision check.
            ws = await store.UpdateShotPromptAsync(ws.Id, "shot-1", rev2, "Baker places sourdough on oak counter.");
            Assert.Equal("Baker places sourdough on oak counter.", ws.Prompts!.Single().Prompt);

            // AI Fix planner fallback removes speech from Scene Memory & clears timeline without triggering video render.
            var noSpeechPlan = await SceneAiFixPlanner.PlanAsync(
                ws,
                new AgctorSDK.Host.Models.SceneMemory.AiFixPlanRequest("Remove all speech from Scene Memory and clear the speech track."),
                clients: null,
                defaultModel: "",
                CancellationToken.None);
            Assert.Contains(noSpeechPlan.SceneMemoryEdits, e => e.Action == "delete-dialogue");
            Assert.Contains(noSpeechPlan.TimelineActions, a => a.Action == "clear-speech" && a.StripVocals);
            Assert.Empty(noSpeechPlan.VideoActions);

            // AI Fix planner fallback plans script update + anchored clip regeneration when video is requested.
            var videoPlan = await SceneAiFixPlanner.PlanAsync(
                ws,
                new AgctorSDK.Host.Models.SceneMemory.AiFixPlanRequest(
                    "Update Clip 1 script and regenerate Clip 1 video showing golden steam rising.",
                    ClipSlot: 1,
                    Clips: [new(1, 15, "shot-1", "Clip 1"), new(2, 15, null, "Clip 2")]),
                clients: null,
                defaultModel: "",
                CancellationToken.None);
            Assert.Contains(videoPlan.SceneMemoryEdits, e => e.Action == "update-shot-prompt" && e.ClipSlot == 1);
            var vid = Assert.Single(videoPlan.VideoActions);
            Assert.Equal(1, vid.ClipSlot);
            Assert.True(vid.KeepLaterClips);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("None", true)]
    [InlineData("none", true)]
    [InlineData("Baker: None", true)]
    [InlineData("Clip 1 · Baker: None", true)]
    [InlineData("None None", true)]
    [InlineData("(none)", true)]
    [InlineData("[N/A]", true)]
    [InlineData("Silent", true)]
    [InlineData("No dialogue.", true)]
    [InlineData("No spoken dialogue", true)]
    [InlineData("...", true)]
    [InlineData("Fresh sourdough is ready.", false)]
    [InlineData("None of the loaves burned.", false)]
    [InlineData("No.", false)]
    [InlineData("Hello", false)]
    public void IsPlaceholderSpeechText_rejects_placeholder_tokens_and_preserves_real_speech(string? text, bool expectedPlaceholder)
    {
        Assert.Equal(expectedPlaceholder, SceneNativeSpeech.IsPlaceholderSpeechText(text));
    }
}
