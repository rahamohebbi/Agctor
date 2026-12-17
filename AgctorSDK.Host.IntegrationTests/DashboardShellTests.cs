using System.Text.RegularExpressions;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class DashboardShellTests : IDisposable
{
    private readonly AgctorWebApplicationFactory _factory = new();
    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task All_dashboard_routes_render_one_accessible_shell_and_keep_their_page_controls()
    {
        using var client = _factory.CreateClient();
        string[] routes = ["", "/Agents", "/AgentDetail/LLMAgent", "/Scenarios", "/ScenarioRun", "/Tools",
            "/Goals", "/ActorRuntime?runtime=Orleans", "/RagProviders?provider=LightRAG", "/SceneMemory",
            "/SceneMemoryTimeline", "/SceneMemoryEvaluation", "/CodeGraph", "/ProjectMemory",
            "/ProjectMemory/Agents", "/ProjectMemory/Agents/Edit", "/ProjectMemory/Templates",
            "/ProjectMemory/Playground", "/ProjectMemory/Pipeline", "/ProjectMemory/Projects",
            "/ProjectMemory/Schema", "/ProjectMemory/Workspace", "/ProjectMemory/ResolutionReview",
            "/ProjectMemory/Maintenance"];
        foreach (var route in routes)
        {
            var html = await client.GetStringAsync("/Dashboard" + route);
            foreach (var id in new[] { "main-content", "mobile-nav-panel", "mobile-nav-toggle", "agctor-theme-toggle",
                         "pm-nav-toggle", "pm-nav-menu", "ui-search" })
                Assert.Single(Regex.Matches(html, $" id=\"{id}\""));
            var nav = html[html.IndexOf("id=\"mobile-nav-panel\"", StringComparison.Ordinal)..];
            nav = nav[..nav.IndexOf("</nav>", StringComparison.Ordinal)];
            var active = Assert.Single(Regex.Matches(nav, """<a href="([^"]+)"[^>]*aria-current="page"[^>]*>"""));
            var expected = route.Split('?')[0] switch
            {
                "/AgentDetail/LLMAgent" => "/Agents",
                "/ScenarioRun" => "/Scenarios",
                "/SceneMemoryTimeline" or "/SceneMemoryEvaluation" => "/SceneMemory",
                "/ProjectMemory/Agents/Edit" => "/ProjectMemory/Agents",
                var path => path
            };
            Assert.Equal("/Dashboard" + expected, active.Groups[1].Value);
            Assert.Contains("dashboard/navigation.js", html);
            Assert.Contains("dashboard-utilities.min.css", html);
            Assert.Contains("href=\"/Dashboard/ProjectMemory/ResolutionReview\"", nav);
            if (route == "/CodeGraph")
                foreach (var id in new[] { "cc-goal", "cc-project", "cc-model", "cc-graph", "cc-send", "llm-model-select" })
                    Assert.Contains($"id=\"{id}\"", html);
            if (route == "")
                foreach (var id in new[] { "overview-content", "llm-model-select", "op-manager", "sb-install", "sb-provider" })
                    Assert.Contains($"id=\"{id}\"", html);
        }
    }
}
