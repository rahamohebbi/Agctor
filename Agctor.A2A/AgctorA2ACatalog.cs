using AgctorSDK.Core.Agents;
using AgctorSDK.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Agctor.A2A;

/// <summary>
/// Builds Agent Card skills from agents already registered by AddAgctor().
/// Root agents (no parent) are listed first. A registered type is added only
/// when no live agent already uses that id.
/// </summary>
public sealed class AgctorA2ACatalog
{
    private readonly IServiceProvider _services;
    private readonly AgctorA2AOptions _options;

    public AgctorA2ACatalog(IServiceProvider services, AgctorA2AOptions options)
    {
        _services = services;
        _options = options;
    }

    public async Task<IReadOnlyList<AgctorSkill>> ListAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        var skills = new List<AgctorSkill>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var registry = _services.GetService<IAgentRegistry>();
        if (registry != null)
        {
            var agents = (await registry.GetAllAgentsAsync()).ToList();
            foreach (var agent in agents.Where(agent => string.IsNullOrEmpty(agent.ParentAgentId)))
            {
                AddAgent(skills, seen, agent);
            }

            foreach (var agent in agents.Where(agent => !string.IsNullOrEmpty(agent.ParentAgentId)))
            {
                AddAgent(skills, seen, agent);
            }
        }

        var types = _services.GetService<IOptions<AgentTypeOptions>>()?.Value;
        if (types != null)
        {
            foreach (var pair in types.AgentTypes)
            {
                if (!seen.Add(pair.Key))
                {
                    continue;
                }

                skills.Add(new AgctorSkill(
                    pair.Key,
                    pair.Key,
                    pair.Value.Name,
                    pair.Value.Name,
                    Agent: null));
            }
        }

        return skills;
    }

    public global::A2A.AgentCard CreateCard(string interfaceUrl)
    {
        return new global::A2A.AgentCard
        {
            Name = _options.Name,
            Description = _options.Description,
            Version = _options.AgentVersion,
            SupportedInterfaces =
            [
                new global::A2A.AgentInterface
                {
                    Url = interfaceUrl,
                    ProtocolBinding = "JSONRPC",
                    ProtocolVersion = "1.0"
                }
            ],
            DefaultInputModes = ["text/plain"],
            DefaultOutputModes = ["text/plain"],
            Capabilities = new global::A2A.AgentCapabilities
            {
                Streaming = true,
                PushNotifications = false
            },
            Skills = []
        };
    }

    public async Task RefreshAsync(global::A2A.AgentCard card, string interfaceUrl, CancellationToken cancellationToken = default)
    {
        if (card.SupportedInterfaces.Count > 0)
        {
            card.SupportedInterfaces[0].Url = interfaceUrl;
        }

        var skills = await ListAsync(cancellationToken);
        card.Skills = skills.Select(skill => new global::A2A.AgentSkill
        {
            Id = skill.Id,
            Name = skill.Name,
            Description = skill.Description,
            Tags = [skill.Tag]
        }).ToList();
    }

    private static void AddAgent(List<AgctorSkill> skills, HashSet<string> seen, IAgent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.Id) || !seen.Add(agent.Id))
        {
            return;
        }

        var name = string.IsNullOrWhiteSpace(agent.Name) ? agent.Id : agent.Name!;
        var description = string.IsNullOrWhiteSpace(agent.Description) ? name : agent.Description!;
        var tag = string.IsNullOrWhiteSpace(agent.ActorType) ? "agent" : agent.ActorType;
        skills.Add(new AgctorSkill(agent.Id, name, description, tag, agent));
    }
}

/// <summary>One skill the gateway can advertise, and the live agent behind it when one exists.</summary>
public sealed record AgctorSkill(string Id, string Name, string Description, string Tag, IAgent? Agent);
