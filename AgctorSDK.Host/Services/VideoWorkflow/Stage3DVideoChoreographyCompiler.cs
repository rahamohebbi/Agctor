using System.Text;
using System.Text.RegularExpressions;
using AgctorSDK.Core.SceneMemory;

namespace AgctorSDK.Host.Services.VideoWorkflow;

public sealed record Stage3DClipChoreographyDirective(
    int ClipNumber,
    double SourceStartSec,
    double SourceEndSec,
    string SetArchitectureSummary,
    string CameraTrajectoryDirective,
    string SubjectBlockingDirective,
    string SoundAndSpeechDirective,
    string? ExpectedPrimaryCameraMotion);

/// <summary>
/// Slices verified Cynelo3D spatial truth (<see cref="SceneSetBlueprint"/> and <see cref="SceneShotStaging"/>)
/// from Scene Memory into per-clip choreographic directives for the Video Planner, Render Boundary Guidance,
/// Audio/Foley cue alignment, and Visual Critic 3D-vs-Video verification.
/// </summary>
public static partial class Stage3DVideoChoreographyCompiler
{
    [GeneratedRegex(@"^(?<start>\d+(?:\.\d+)?)s-(?<end>\d+(?:\.\d+)?)s(?:\s*\[(?<kind>[^\]]+)\])?:\s*(?<desc>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TimedLineRegex();

    public static SceneShotStaging? SelectActiveStaging(SceneVideoState state)
    {
        if (state.VerifiedShotStagings is not { Count: > 0 } stagings)
            return null;

        if (!string.IsNullOrWhiteSpace(state.Input?.Stage3DStageId))
        {
            var matched = stagings.LastOrDefault(s =>
                string.Equals(s.StageId, state.Input.Stage3DStageId, StringComparison.OrdinalIgnoreCase));
            if (matched != null) return matched;
        }

        return stagings[^1];
    }

    // Capture the original slot range before replacement shots are appended to memory.
    // The same source span drives planning, retries, camera review and clip-local foley.
    public static SceneStageWindow? ReplacementWindow(SceneVideoState state, SceneWorkspace workspace, int count)
    {
        if (state.Input.KeepLaterClips != true || state.Input.ReplaceClipIndex is not { } slot ||
            slot < 1 || count < 1 || workspace.Prompts is not { Count: > 0 } shots ||
            state.FilmClipCount is { } filmCount && filmCount != shots.Count ||
            slot - 1 + count > shots.Count || shots.Any(s => s.DurationSeconds is not > 0))
            return null;
        var total = shots.Sum(s => s.DurationSeconds!.Value);
        var start = shots.Take(slot - 1).Sum(s => s.DurationSeconds!.Value);
        var end = start + shots.Skip(slot - 1).Take(count).Sum(s => s.DurationSeconds!.Value);
        return new(start / total, end / total);
    }

    private static (double Offset, double Scale) SourceMapping(SceneVideoState state, double stageDur, double totalVideoSec)
    {
        var span = state.ReplacementStageWindow ?? new SceneStageWindow(0, 1);
        return (stageDur * span.StartFraction, stageDur * (span.EndFraction - span.StartFraction) / totalVideoSec);
    }

    public static IReadOnlyList<Stage3DClipChoreographyDirective>? BuildPlannerDirectives(
        SceneVideoState state,
        IReadOnlyList<int> durations)
    {
        var staging = SelectActiveStaging(state);
        if (staging == null || durations.Count == 0)
            return null;

        // Prefer the room whose fixed objects actually participate in this staging.
        var ids = staging.EntityTransforms.Select(t => t.EntityId).ToHashSet(StringComparer.Ordinal);
        var set = state.VerifiedSetBlueprints?.Where(b => b.WorkspaceId == staging.WorkspaceId)
            .OrderByDescending(b => b.AnchoredFurniture.Count(f => ids.Contains(f.EntityId))).FirstOrDefault();
        var setSummary = BuildSetSummary(set);
        double totalVideoSec = Math.Max(1.0, durations.Sum());
        double stageDur = staging.DurationSeconds > 0.5 ? staging.DurationSeconds : totalVideoSec;
        var (offset, scale) = SourceMapping(state, stageDur, totalVideoSec);

        var directives = new List<Stage3DClipChoreographyDirective>(durations.Count);
        double videoCursor = 0.0;

        for (int i = 0; i < durations.Count; i++)
        {
            double clipVideoStart = videoCursor;
            double clipVideoEnd = videoCursor + durations[i];
            videoCursor = clipVideoEnd;

            double srcStart = Math.Round(offset + clipVideoStart * scale, 2);
            double srcEnd = Math.Round(offset + clipVideoEnd * scale, 2);

            var overlappingShots = staging.CameraShots
                .Where(s => s.EndSec > srcStart + 0.05 && s.StartSec < srcEnd - 0.05)
                .OrderBy(s => s.StartSec)
                .ToList();
            if (overlappingShots.Count == 0 && staging.CameraShots.Count > 0)
                overlappingShots.Add(staging.CameraShots[^1]);

            var camDirective = BuildCameraDirective(overlappingShots, srcStart, srcEnd, durations[i]);
            var blockingDirective = BuildBlockingDirective(staging, set, srcStart, srcEnd, stageDur, durations[i]);
            var soundDirective = BuildSoundDirective(staging, state, srcStart, srcEnd);
            var primaryMotion = InferPrimaryCameraMotion(overlappingShots);

            directives.Add(new Stage3DClipChoreographyDirective(
                ClipNumber: i + 1,
                SourceStartSec: srcStart,
                SourceEndSec: srcEnd,
                SetArchitectureSummary: setSummary,
                CameraTrajectoryDirective: camDirective,
                SubjectBlockingDirective: blockingDirective,
                SoundAndSpeechDirective: soundDirective,
                ExpectedPrimaryCameraMotion: primaryMotion));
        }

        return directives;
    }

    public static string? BuildRenderGuidanceBlock(SceneVideoState state, int clipZeroIndex)
    {
        if (state.Clips.Count == 0)
        {
            var single = BuildPlannerDirectives(state, [Math.Max(5, state.Input?.ClipSeconds ?? 10)]);
            return single is { Count: > 0 } ? FormatRenderBlock(single[0]) : null;
        }

        var durations = state.Clips.Select(c => Math.Max(1, c.DurationSeconds)).ToArray();
        var directives = BuildPlannerDirectives(state, durations);
        if (directives == null || clipZeroIndex < 0 || clipZeroIndex >= directives.Count)
            return null;

        return FormatRenderBlock(directives[clipZeroIndex]);
    }

    private static string FormatRenderBlock(Stage3DClipChoreographyDirective d)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("3D PREVISUALIZATION CHOREOGRAPHY LOCK");
        sb.AppendLine("Follow the approved Cynelo3D animation layout, subject screen trajectory, and camera transition closely (do not invent conflicting camera angles or reversed movements):");
        if (!string.IsNullOrWhiteSpace(d.SetArchitectureSummary))
            sb.AppendLine("- Set & Spatial Layout: " + d.SetArchitectureSummary);
        if (!string.IsNullOrWhiteSpace(d.CameraTrajectoryDirective))
            sb.AppendLine("- Camera Position & Transition: " + d.CameraTrajectoryDirective);
        if (!string.IsNullOrWhiteSpace(d.SubjectBlockingDirective))
            sb.AppendLine("- Character & Object Blocking: " + d.SubjectBlockingDirective);
        if (!string.IsNullOrWhiteSpace(d.SoundAndSpeechDirective))
            sb.AppendLine("- Audio / Lip Discipline: " + d.SoundAndSpeechDirective);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Deterministically checks whether measured camera motion in the rendered AI video blatantly
    /// contradicts the Cynelo3D camera movement direction (e.g., 3D trucks right while video pans left,
    /// or 3D dollies in while video zooms/pulls out).
    /// </summary>
    public static string? VerifyRenderedCameraAgainst3D(
        SceneVideoState state,
        int clipZeroIndex,
        SceneVideoEvidence? evidence)
    {
        if (evidence == null || state.Clips.Count == 0) return null;
        var durations = state.Clips.Select(c => Math.Max(1, c.DurationSeconds)).ToArray();
        var directives = BuildPlannerDirectives(state, durations);
        if (directives == null || clipZeroIndex < 0 || clipZeroIndex >= directives.Count)
            return null;

        var expected = directives[clipZeroIndex].ExpectedPrimaryCameraMotion;
        if (string.IsNullOrWhiteSpace(expected)) return null;

        var measured = evidence.OpeningCamera ?? evidence.EndingCamera;
        if (measured == null || measured.Stability < 0.45 || string.Equals(measured.Speed, "still", StringComparison.OrdinalIgnoreCase))
            return null;

        var m = (measured.Movement ?? "").Trim().ToLowerInvariant();
        bool conflict = expected switch
        {
            "truck-right" or "orbit-right" => m is "pan-left" or "truck-left",
            "truck-left" or "orbit-left" => m is "pan-right" or "truck-right",
            "dolly-in" => m is "zoom-out" or "dolly-out" && measured.ZoomRate < -0.02,
            "dolly-out" => m is "zoom-in" or "dolly-in" && measured.ZoomRate > 0.02,
            "crane-up" => m is "tilt-down" or "crane-down" && measured.TiltY < -0.02,
            "crane-down" => m is "tilt-up" or "crane-up" && measured.TiltY > 0.02,
            _ => false
        };

        return conflict
            ? $"3D animation camera mismatch: Cynelo3D specified '{expected}', but the generated video camera moved '{m}'."
            : null;
    }

    /// <summary>
    /// Converts 3D foley cues overlapping this clip into grounded <see cref="SceneVisualCue"/> items
    /// when VLM cue sampling found no action-hit foley cues (especially helpful when sound was unspecified).
    /// </summary>
    public static IReadOnlyList<SceneVisualCue> ExtractGrounded3DFoleyCues(
        SceneVideoState state,
        int clipZeroIndex,
        int clipDurationSeconds)
    {
        var staging = SelectActiveStaging(state);
        if (staging?.SoundCues is not { Count: > 0 } rawCues || state.Clips.Count == 0)
            return [];

        double totalVideoSec = Math.Max(1.0, state.Clips.Sum(c => Math.Max(1, c.DurationSeconds)));
        double stageDur = staging.DurationSeconds > 0.5 ? staging.DurationSeconds : totalVideoSec;
        var (offset, scale) = SourceMapping(state, stageDur, totalVideoSec);

        double videoStart = state.Clips.Take(clipZeroIndex).Sum(c => Math.Max(1, c.DurationSeconds));
        double srcStart = offset + videoStart * scale;
        double srcEnd = offset + (videoStart + clipDurationSeconds) * scale;

        var cues = new List<SceneVisualCue>();
        foreach (var line in rawCues)
        {
            var m = TimedLineRegex().Match(line);
            if (!m.Success) continue;
            var kind = m.Groups["kind"].Value;
            if (!string.Equals(kind, "foley", StringComparison.OrdinalIgnoreCase)) continue;
            if (!double.TryParse(m.Groups["start"].Value, System.Globalization.CultureInfo.InvariantCulture, out var cs)) continue;
            if (!double.TryParse(m.Groups["end"].Value, System.Globalization.CultureInfo.InvariantCulture, out var ce)) continue;

            double ovStart = Math.Max(srcStart, cs);
            double ovEnd = Math.Min(srcEnd, ce);
            if (ovEnd <= ovStart + 0.1) continue;

            double localStart = Math.Clamp((ovStart - srcStart) / Math.Max(0.01, scale), 0, Math.Max(0.2, clipDurationSeconds - 0.25));
            double localEnd = Math.Clamp((ovEnd - srcStart) / Math.Max(0.01, scale), localStart + 0.25, clipDurationSeconds);
            cues.Add(new SceneVisualCue(
                Math.Round(localStart, 2),
                Math.Round(localEnd, 2),
                "action-hit",
                "3d-stage",
                m.Groups["desc"].Value.Trim(),
                0.85));
        }
        return cues;
    }

    private static string BuildSetSummary(SceneSetBlueprint? bp)
    {
        if (bp == null) return "";
        var parts = new List<string>
        {
            $"{bp.Name} ({bp.EnvironmentType}, {bp.WidthMeters:0.#}m x {bp.DepthMeters:0.#}m, {bp.Atmosphere} atmosphere)"
        };
        if (bp.Openings is { Count: > 0 })
        {
            parts.Add("openings: " + string.Join(", ", bp.Openings.Select(o => $"{o.Kind} on {o.Wall} wall")));
        }
        if (bp.AnchoredFurniture is { Count: > 0 })
        {
            parts.Add("anchored set pieces: " + string.Join(", ", bp.AnchoredFurniture.Take(6).Select(f =>
                $"{f.Name} ({DescribeRoomZone(f.Position, bp.WidthMeters, bp.DepthMeters)})")));
        }
        return string.Join("; ", parts) + ".";
    }

    private static string BuildCameraDirective(IReadOnlyList<SceneVerifiedCameraShot> shots, double start, double end, int seconds)
    {
        if (shots.Count == 0) return "Smooth eye-level 35mm dolly-in maintaining clear three-quarter subject framing.";
        var pieces = new List<string>(shots.Count);
        foreach (var s in shots)
        {
            var timing = LocalTimes(s.StartSec, s.EndSec, start, end, seconds);
            // Rebuild legacy summaries with literal "02f" coordinates or a malformed
            // blend duration from the numeric fields, without mutating Scene Memory.
            var summary = s.ScreenTrajectorySummary;
            var duration = Math.Min(s.TransitionDurationSec ?? 1.2, Math.Max(0, s.EndSec - s.StartSec));
            bool blend = string.Equals(s.ContinuityIn, "Blend", StringComparison.OrdinalIgnoreCase);
            var durationText = FormattableString.Invariant($"{duration:0.0}s");
            if (!string.IsNullOrWhiteSpace(summary) && !summary.Contains("02f", StringComparison.OrdinalIgnoreCase) &&
                (!blend || (s.StartSec >= start && summary.Contains($"({durationText})", StringComparison.Ordinal))))
            {
                pieces.Add($"{timing}: {summary}");
                continue;
            }
            var prefix = blend && s.StartSec >= start ? $"Smooth blend transition ({durationText}) into " : "";
            var motion = !string.IsNullOrWhiteSpace(s.CameraDescription) ? s.CameraDescription : s.Movement;
            pieces.Add(FormattableString.Invariant($"{timing}: {prefix}{s.LensMm:0}mm {s.Angle} {s.ShotSize} ({motion}, pitch {s.PitchDeg:0.#}°, azimuth {s.AzimuthDeg:0.#}°)"));
        }
        return string.Join(" -> ", pieces);
    }

    private static string LocalTimes(double from, double to, double start, double end, int seconds)
    {
        double Local(double t) => Math.Clamp((t - start) / Math.Max(0.01, end - start), 0, 1) * seconds;
        return FormattableString.Invariant($"{Local(from):0.##}s-{Local(to):0.##}s");
    }

    private static string BuildBlockingDirective(SceneShotStaging staging, SceneSetBlueprint? set,
        double srcStart, double srcEnd, double stageDur, int seconds)
    {
        var segments = new List<string>();
        if (staging.ActionBeats is { Count: > 0 })
        {
            foreach (var beat in staging.ActionBeats)
            {
                var m = TimedLineRegex().Match(beat);
                if (m.Success &&
                    double.TryParse(m.Groups["start"].Value, System.Globalization.CultureInfo.InvariantCulture, out var bs) &&
                    double.TryParse(m.Groups["end"].Value, System.Globalization.CultureInfo.InvariantCulture, out var be))
                {
                    if (be > srcStart + 0.05 && bs < srcEnd - 0.05)
                        segments.Add($"{LocalTimes(bs, be, srcStart, srcEnd, seconds)}: {m.Groups["desc"].Value}");
                }
                else
                {
                    segments.Add(beat);
                }
            }
        }

        var actions = string.Join("; ", segments);
        foreach (var entity in staging.EntityTransforms.Take(24))
        {
            var et = SceneMotionPath.Slice(entity, srcStart, srcEnd);
            double dx = et.EndPosition.X - et.StartPosition.X;
            double dz = et.EndPosition.Z - et.StartPosition.Z;
            double dist = Math.Sqrt(dx * dx + dz * dz);
            if (dist > 0.35)
            {
                string dir = Math.Abs(dx) >= Math.Abs(dz)
                    ? (dx < 0 ? "right-to-left (-X)" : "left-to-right (+X)")
                    : (dz < 0 ? "foreground-toward-back-wall (-Z)" : "back-toward-foreground (+Z)");
                // Only whole-stage endpoints are known. Replaying their full displacement
                // in every clip makes a subject walk again after reaching the mark.
                var whole = srcStart <= 0.01 && srcEnd >= stageDur - 0.01;
                if (!whole && et.MotionPath == null && staging.ActionBeats is { Count: > 0 } &&
                    !actions.Contains(et.Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (SceneSpatialBlocking.Approach(set, et) is { } route)
                    segments.Insert(0, $"During {et.Name}’s approach only, continue from the current position. {route}");
                else if (whole || et.MotionPath != null)
                    segments.Add(FormattableString.Invariant($"{et.Name} travels {dist:0.0}m {dir}"));
            }
            else if (!string.IsNullOrWhiteSpace(et.StartSurfaceEntityId))
            {
                var surface = staging.EntityTransforms.FirstOrDefault(e => e.EntityId == et.StartSurfaceEntityId);
                segments.Add($"{et.Name} rests on {surface?.Name ?? et.StartSurfaceEntityId}");
            }
        }

        if (set?.AnchoredFurniture.Count > 0 && segments.Count > 0)
            segments.Add("Keep solid set pieces fixed. Follow a continuous visible path around their edges; preserve clearance, natural occlusion and weight-bearing contact. Stay at the mark once the action is complete.");
        return segments.Count > 0 ? string.Join("; ", segments.Distinct()) :
            staging.ActionBeats is { Count: > 0 } ? "" : staging.Summary;
    }

    private static string BuildSoundDirective(SceneShotStaging staging, SceneVideoState state, double srcStart, double srcEnd)
    {
        bool silentSpeech = state.ExpectedSpeechLanguage == "none" ||
                            (staging.SoundCues?.Any(c => c.Contains("[dialogue_policy]", StringComparison.OrdinalIgnoreCase)) == true &&
                             !SceneNativeSpeech.HasExplicitSpokenLines(state.Input?.Prompt));

        var notes = new List<string>();
        if (silentSpeech)
            notes.Add("No spoken dialogue — keep character mouths closed (no hallucinated speech)");

        if (staging.SoundCues is { Count: > 0 })
        {
            foreach (var sc in staging.SoundCues)
            {
                if (sc.Contains("[dialogue_policy]", StringComparison.OrdinalIgnoreCase)) continue;
                var m = TimedLineRegex().Match(sc);
                if (m.Success &&
                    double.TryParse(m.Groups["start"].Value, System.Globalization.CultureInfo.InvariantCulture, out var ss) &&
                    double.TryParse(m.Groups["end"].Value, System.Globalization.CultureInfo.InvariantCulture, out var se) &&
                    se > srcStart + 0.05 && ss < srcEnd - 0.05)
                {
                    notes.Add(m.Groups["desc"].Value.Trim());
                }
            }
        }
        return string.Join("; ", notes.Take(4));
    }

    private static string? InferPrimaryCameraMotion(IReadOnlyList<SceneVerifiedCameraShot> shots)
    {
        if (shots.Count == 0) return null;
        var primary = shots[0];
        var desc = (primary.CameraDescription ?? "").Trim().ToLowerInvariant();
        if (desc is "dolly-in" or "dolly-out" or "truck-left" or "truck-right" or "orbit-left" or "orbit-right" or "crane-up" or "crane-down" or "static")
            return desc;

        return (primary.Movement ?? "").Trim().ToLowerInvariant() switch
        {
            "dollyin" => "dolly-in",
            "dollyout" => "dolly-out",
            "truckleft" => "truck-left",
            "truckright" => "truck-right",
            "orbitleft" => "orbit-left",
            "orbitright" => "orbit-right",
            "craneup" => "crane-up",
            "cranedown" => "crane-down",
            "static" => "static",
            _ => null
        };
    }

    private static string DescribeRoomZone(SceneVec3 p, double w, double d)
    {
        string ns = p.Z < -d * 0.22 ? "back/north" : p.Z > d * 0.22 ? "front/south" : "mid-depth";
        string ew = p.X < -w * 0.22 ? "left/west" : p.X > w * 0.22 ? "right/east" : "center";
        return $"{ns} {ew}".Trim();
    }
}
