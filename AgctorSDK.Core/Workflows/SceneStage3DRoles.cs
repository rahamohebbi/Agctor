using System;
using System.Collections.Generic;
using System.Linq;

namespace AgctorSDK.Core.Workflows;

/// <summary>
/// Role boundaries for the independent 3D Stage multi-agent graph (scene-stage-3d).
/// 3D Director coordinates, turns critic findings into specialist repair orders, self-heals
/// camera/wall issues, and only pauses the creator when repairs are stuck — never calling specialist tools directly.
/// </summary>
public static class SceneStage3DRoles
{
    public const string Director = "3D Director";
    public const string Architect = "Set & Asset Architect";
    public const string Blocking = "Spatial Blocking agent";
    public const string Cinematographer = "Cinematographer";
    public const string Render = "Stage Render agent";
    public const string VisionCritic = "3D Vision critic";
    public const string Memory = "Scene Memory agent";

    public static readonly string[] Agents =
    [
        Director, Architect, Blocking, Cinematographer, Render, VisionCritic, Memory
    ];

    public static readonly string[] DirectorTools = [];
    public static readonly string[] ArchitectTools = ["Ollama", "Scene Memory"];
    public static readonly string[] BlockingTools = ["Ollama", "Scene Memory"];
    public static readonly string[] CinematographerTools = ["Ollama", "Scene Memory"];
    public static readonly string[] RenderTools = ["Cynelo3D Stage Compiler", "3D Multi-View Snapshotter"];
    public static readonly string[] VisionCriticTools = ["Ollama", "3D Multi-View Snapshotter"];
    public static readonly string[] MemoryTools = ["Scene Memory"];

    public static string Owner(AgentRun run)
    {
        if (run.Reply != null)
        {
            return Director;
        }

        return run.Phase switch
        {
            "initialize" or "commit" => Memory,
            "architect" => Architect,
            "blocking" => Blocking,
            "cinematography" => Cinematographer,
            "compile" => Render,
            "critic" => VisionCritic,
            _ => Director // "triage", "finish", human escalation
        };
    }

    public static IReadOnlyList<string> ToolsFor(string role) => role switch
    {
        Director => DirectorTools,
        Architect => ArchitectTools,
        Blocking => BlockingTools,
        Cinematographer => CinematographerTools,
        Render => RenderTools,
        VisionCritic => VisionCriticTools,
        Memory => MemoryTools,
        _ => []
    };

    public static bool MayInvoke(string role, string tool)
    {
        var canonical = tool.StartsWith("Ollama", StringComparison.OrdinalIgnoreCase)
            ? "Ollama"
            : tool;
        return ToolsFor(role).Contains(canonical, StringComparer.Ordinal);
    }
}
