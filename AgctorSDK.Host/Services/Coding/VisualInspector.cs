using System.Text.RegularExpressions;
using AgctorSDK.Host.Services.Sandboxes;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace AgctorSDK.Host.Services.Coding;

internal static class VisualInspector
{
    internal static VisualCheck Inspect(CodingScreenshots store, string run, VisualCheck check, CodingState state)
    {
        var target = check.Approval!.Browser!;
        var toggles = new Dictionary<string, int>();
        var frames = check.Frames.Select(frame =>
        {
            var after = store.Evidence(run, frame.Capture);
            var before = frame.Before == null ? default : store.Evidence(run, frame.Before);
            var marks = Compare(state, after.Image!, after.Boxes, before.Image, before.Boxes ?? [], frame.NewPage);
            if (target.Fullscreen && frame.Route == target.Route && frame.Step is "page" or "alternate")
            {
                var buttons = after.Boxes.Where(b => b.Toggle && b.Tag == "button").ToArray();
                toggles[frame.Step] = buttons.Length;
                // A saved change can already be present in the baseline. Locate the
                // control without claiming it was added by the most recent patch.
                if (buttons is [var button] && !marks.Any(m => m.Label == "Fullscreen button"))
                    marks = [new("control", "Fullscreen button", button.X, button.Y, button.Width, button.Height), .. marks];
            }
            return frame with { Marks = marks, Status = frame.Success switch
            {
                true => "passed", false => "failed", _ => "captured"
            }};
        }).ToArray();
        var tests = new List<VisualTest>();
        if (check.Approval.PreviewWarning != null) tests.Add(new("Changed assets outside preview", "inconclusive"));
        foreach (var route in target.Routes)
            if (!frames.Any(f => f.Route == route && f.Step == "page")) tests.Add(new("Missing page " + route, "inconclusive"));
        if (target.Omitted > 0) tests.Add(new($"{target.Omitted} more pages outside this check", "inconclusive"));
        if (target.Responsive && !frames.Any(f => f.Step == "alternate"))
            tests.Add(new("Alternate viewport missing", "inconclusive"));
        if (target.Fullscreen)
        {
            CheckFullscreen(frames[0], "");
            if (target.Responsive && frames.FirstOrDefault(f => f.Step == "alternate") is { } alternate)
                CheckFullscreen(alternate, "alternate-");
        }
        void CheckFullscreen(VisualFrame view, string prefix)
        {
            var toggle = toggles[view.Step];
            tests.Add(new("Identify fullscreen control", toggle == 1 ? "passed" : "inconclusive", view.Step));
            foreach (var step in new[] { "fullscreen", "escape" })
            {
                var success = frames.FirstOrDefault(f => f.Step == prefix + step)?.Success;
                tests.Add(new(step == "fullscreen" ? "Expand to fullscreen" : "Escape restores the page",
                    success switch { false => "failed", true when toggle == 1 => "passed", _ => "inconclusive" }, view.Step));
            }
        }
        if (frames.Any(f => f.Marks!.Any(m => m.Kind == "issue")))
            tests.Add(new("Possible horizontal overflow", "inconclusive"));
        return check with { Frames = frames, Tests = tests.ToArray() };
    }

    // Browser-supplied identifiers may help locate source, but never use them as
    // file paths, instructions or labels. Only surface matches in the actual edits.
    internal static VisualMark[] Compare(CodingState state, byte[] current, BrowserBox[] nodes,
        byte[]? prior, BrowserBox[] old, bool newPage)
    {
        var changes = new List<VisualMark>();
        var repair = Regex.IsMatch(state.Input.Goal, @"\b(fix|repair|resolve|correct)\b", RegexOptions.IgnoreCase);
        var delta = prior == null ? null : new PixelChanges(prior, current);
        var remaining = old.ToList();
        foreach (var box in nodes)
        {
            if (!box.Overflow && (newPage || delta == null)) continue;
            var label = box.Toggle ? "Fullscreen button" : box.Tag switch
            {
                "a" => "Link", "h1" or "h2" or "h3" => "Heading", "p" => "Text", "svg" => "Graphic",
                "img" => "Image", "nav" => "Navigation", "div" or "span" => "Component",
                _ => char.ToUpperInvariant(box.Tag[0]) + box.Tag[1..]
            };
            var source = state.Changes.FirstOrDefault(c => !c.Delete && c.Edits.Any(e =>
                box.Hook is { Length: >= 3 } && e.Replace.Contains(box.Hook, StringComparison.Ordinal) ||
                box.Toggle && Regex.IsMatch(e.Replace, @"full[\s-]?screen", RegexOptions.IgnoreCase)))?.Path;
            void Mark(string kind) => changes.Add(new(kind, label, box.X, box.Y, box.Width, box.Height, source));
            if (box.Overflow) Mark("issue");
            if (newPage || delta == null) continue;
            var match = remaining.FirstOrDefault(b => b.Key == box.Key && b.Tag == box.Tag);
            // Relabeled controls at the same position are edits. Reserve exact keys for later matches.
            match ??= remaining.FirstOrDefault(b => b.Tag == box.Tag && Math.Abs(b.X - box.X) <= 4 &&
                Math.Abs(b.Y - box.Y) <= 4 && nodes.All(n => n.Key != b.Key));
            if (match != null) remaining.Remove(match);
            if (box.Overflow || !delta.Changed(box)) continue;
            if (match == null) Mark("added");
            else if (box.Tag is not ("section" or "nav" or "header" or "footer") ||
                source != null || match.Width != box.Width || match.Height != box.Height)
                Mark(repair ? "fix" : "modified");
        }
        if (delta != null && !newPage)
        {
            foreach (var box in remaining.Where(delta.Changed))
                changes.Add(new("removed", box.Toggle ? "Fullscreen button" : box.Tag + " element",
                    box.X, box.Y, box.Width, box.Height));
            if (changes.Count == 0 && delta.Bounds is { } area) changes.Add(area);
        }
        return changes.OrderBy(m => m.Kind switch { "issue" => 0, "added" => 1, _ => 2 })
            .ThenByDescending(m => m.Source != null).DistinctBy(m => (m.X,m.Y,m.Width,m.Height,m.Kind)).Take(40).ToArray();
    }

    // Summed area table keeps the cost linear in pixels plus visible elements.
    private sealed class PixelChanges
    {
        private readonly int[] sum;
        private readonly int stride;
        public VisualMark? Bounds { get; }
        internal PixelChanges(byte[] before, byte[] after)
        {
            using var a = Image.Load<Rgb24>(before);
            using var b = Image.Load<Rgb24>(after);
            stride = a.Width + 1;
            sum = new int[stride * (a.Height + 1)];
            int left = a.Width, right = 0, top = a.Height, bottom = 0;
            a.ProcessPixelRows(b, (old, current) =>
            {
                for (int y = 0; y < old.Height; y++)
                {
                    var first = old.GetRowSpan(y);
                    var second = current.GetRowSpan(y);
                    int count = 0;
                    for (int x = 0; x < first.Length; x++)
                    {
                        var p = first[x]; var q = second[x];
                        if (Math.Abs(p.R-q.R) + Math.Abs(p.G-q.G) + Math.Abs(p.B-q.B) > 72)
                        {
                            count++;
                            left = Math.Min(left, x); right = Math.Max(right, x);
                            top = Math.Min(top, y); bottom = y;
                        }
                        var i = (y+1)*stride + x+1;
                        sum[i] = sum[i-stride] + count;
                    }
                }
            });
            if (sum[^1] >= 16) Bounds = new("modified", "Changed pixels", left, top, right-left+1, bottom-top+1);
        }
        internal bool Changed(BrowserBox b)
        {
            int i = b.Y*stride + b.X, j = i + b.Height*stride;
            return sum[j+b.Width] - sum[j] - sum[i+b.Width] + sum[i] >= Math.Max(8, b.Width*b.Height/300);
        }
    }
}
