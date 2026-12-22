using AgctorSDK.Core.Interfaces;
using AgctorSDK.Core.Registry;
using AgctorSDK.Core.Rag;
using AgctorSDK.Core.Retrieval;
using AgctorSDK.Extensions.Rag.Providers;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AgctorSDK.Core.Sessions;
using AgctorSDK.Core.Streaming;
using AgctorSDK.Extensions.DependencyInjection;
using AgctorSDK.Core.ProjectMemory.Scenarios;
using AgctorSDK.Host.Mcp;
using AgctorSDK.Host.Models;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.ProjectMemory;
using AgctorSDK.Host.Services.Scenarios;
using AgctorSDK.Host.Services.Sessions;
using AgctorSDK.Host.Services.Traces;
using AgctorSDK.Host.Services.Visual;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.DependencyInjection;

/// <summary>HTTP/MCP/dashboard-specific services that stay in the Host assembly.</summary>
public static class HostWebServiceExtensions
{
    public static IServiceCollection AddAgctorHostWeb(
        this IServiceCollection services,
        IConfiguration configuration,
        int configuredMcpPort)
    {
        services.AddSingleton<AgctorSDK.Core.ProjectMemory.Resolution.Trace.IResolveSpanSink, ResolveSpanTraceSink>();
        services.AddSingleton<IProjectMemoryFileService, ProjectMemoryFileService>();
        services.AddSingleton<IProjectMemoryAgentYamlPersistence, ProjectMemoryAgentYamlPersistence>();
        services.AddSingleton<IUserProjectMemorySettingsService, UserProjectMemorySettingsService>();
        services.AddSingleton<IPlaygroundChatSettingsService, PlaygroundChatSettingsService>();
        services.AddSingleton<ILlmUserSettingsService, LlmUserSettingsService>();
        services.AddSingleton<IOllamaModelCatalog, OllamaModelCatalog>();
        services.AddSingleton<Services.Models.OllamaServers>();
        services.AddMemoryCache();
        services.AddHttpClient("OllamaDiscovery", http => http.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<AgctorSDK.Host.Services.Models.ModelSelectionService>();
        services.AddSingleton<AgctorSDK.Host.Services.Models.ModelCapabilitiesService>();
        services.AddHttpClient(OllamaDecisionClient.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(2));
        services.AddSingleton<IOllamaDecisionClient, OllamaDecisionClient>();
        services.AddSingleton<ScenarioFlowDecisionRouter>();

        services.AddSingleton<IAgentRegistry, InMemoryAgentRegistry>();
        services.AddSingleton<IAgentOutputStreamRegistry, AgentOutputStreamRegistry>();
        services.AddSingleton<IMessageDispatcher, MessageDispatcher>();
        services.AddAgctorToolCatalog(configuration);
        services.AddSingleton<IToolAgentsInsightService, ToolAgentsInsightService>();
        services.AddSingleton<IPersonaHostToolsService, PersonaHostToolsService>();
        services.AddSingleton<IToolInvoker, ToolInvoker>();

        services.AddAgctorSceneMemory(configuration["Agctor:SceneMemory:StorePath"]
            ?? Path.Combine(AppContext.BaseDirectory, "data", "scene-memory.db"));
        services.Configure<ScenePromptRuntimeOptions>(configuration.GetSection("Agctor:SceneMemory:Interpretation"));
        // The interpreter owns per-call and whole-preview deadlines, including cancellation during repairs.
        services.AddHttpClient(OllamaScenePromptInterpreter.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan).AddHttpMessageHandler(() => new Services.VideoWorkflow.SceneVideoTraceHandler("ollama"));
        services.AddSingleton<IScenePromptInterpreter, OllamaScenePromptInterpreter>();
        services.AddSingleton<ScenePromptService>();
        services.AddSingleton<SceneMemoryEvaluationService>();

        services.Configure<Services.VideoWorkflow.SceneVideoOptions>(configuration.GetSection("Agctor:SceneVideo"));
        services.Configure<Services.VideoWorkflow.SceneVideoTopologyOptions>(configuration.GetSection("Agctor:SceneVideo:Topology"));
        services.Configure<Services.Stage3DWorkflow.Stage3DOptions>(configuration.GetSection("Agctor:Stage3D"));
        services.AddSingleton(_ => new AgctorSDK.Core.Workflows.SqliteAgentRunStore(
            configuration["Agctor:SceneVideo:StorePath"] ?? Path.Combine(AppContext.BaseDirectory, "data", "agent-runs.db")));
        services.AddSingleton<AgctorSDK.Core.Workflows.IAgentRunStore>(sp => sp.GetRequiredService<AgctorSDK.Core.Workflows.SqliteAgentRunStore>());
        services.AddSingleton<AgctorSDK.Core.Workflows.IGraphBridge>(sp => sp.GetRequiredService<AgctorSDK.Core.Workflows.SqliteAgentRunStore>());
        services.AddHttpClient("SceneVideoPlanner", client => client.Timeout = Timeout.InfiniteTimeSpan).AddHttpMessageHandler(() => new Services.VideoWorkflow.SceneVideoTraceHandler("ollama"));
        services.AddHttpClient("SceneVideoRenderer", client => client.Timeout = TimeSpan.FromSeconds(60)).AddHttpMessageHandler(() => new Services.VideoWorkflow.SceneVideoTraceHandler("cynelo"));
        services.AddHttpClient("Cynelo3DStage", client => client.Timeout = TimeSpan.FromSeconds(90));
        services.AddSingleton<Services.Stage3DWorkflow.ICynelo3DClient, Services.Stage3DWorkflow.HttpCynelo3DClient>();
        services.AddSingleton<Services.Stage3DWorkflow.IStage3DSetArchitect, Services.Stage3DWorkflow.OllamaStage3DSetArchitect>();
        services.AddSingleton<Services.Stage3DWorkflow.IStage3DSpatialBlocker, Services.Stage3DWorkflow.OllamaStage3DSpatialBlocker>();
        services.AddSingleton<Services.Stage3DWorkflow.IStage3DCinematographer, Services.Stage3DWorkflow.OllamaStage3DCinematographer>();
        services.AddSingleton<Services.Stage3DWorkflow.IStage3DVisionCritic, Services.Stage3DWorkflow.OllamaStage3DVisionCritic>();
        services.AddSingleton<Services.Stage3DWorkflow.SceneStage3DLoop>();
        services.AddSingleton<Services.VideoWorkflow.ISceneVideoPlanner, Services.VideoWorkflow.OllamaSceneVideoPlanner>();
        services.AddSingleton<Services.VideoWorkflow.ISceneVideoRenderer, Services.VideoWorkflow.HttpSceneVideoRenderer>();
        services.AddSingleton<Services.VideoWorkflow.ISceneVideoStoryGateway, Services.VideoWorkflow.HttpSceneVideoStoryGateway>();
        services.AddHttpClient("SceneVideoProduction", client => client.Timeout = TimeSpan.FromMinutes(6)).AddHttpMessageHandler(() => new Services.VideoWorkflow.SceneVideoTraceHandler("cynelo"));
        services.AddSingleton<Services.VideoWorkflow.ISceneVideoProduction, Services.VideoWorkflow.HttpSceneVideoProduction>();
        services.AddSingleton<Services.VideoWorkflow.ISceneVideoCritic, Services.VideoWorkflow.OllamaSceneVideoCritic>();
        services.AddSingleton<Services.VideoWorkflow.ISceneAudioEngineer, Services.VideoWorkflow.OllamaSceneAudioEngineer>();
        services.AddSingleton<Services.VideoWorkflow.ISceneMusicComposerLlm, Services.VideoWorkflow.OllamaSceneMusicComposerLlm>();
        // Topology catalog resolves after IScenarioCatalog (registered below) so admission→audio migration can read the flow.
        services.AddHttpClient("Coding", client => client.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton(sp => new AgctorSDK.CodeGraph.Workspace.SourceIndex(
            sp.GetRequiredService<Services.Coding.CodingWorkspace>().IndexDirectory));
        services.AddSingleton<Services.Coding.CodingWorkspace>();
        services.AddSingleton<Services.Coding.CodingRetrieval>();
        services.TryAddSingleton<IRetrievalProvider<RagPassageQuery, RagQueryResult>, LocalPassageRetriever>();
        services.AddSingleton<Services.Coding.CodingMemory>();
        services.AddSingleton<Services.Coding.ICodingModel, Services.Coding.CodingModel>();
        services.AddSingleton<Services.Coding.CodingFileAgent>();
        services.AddSingleton<Services.Sandboxes.MicrosandboxProvider>();
        services.AddSingleton<Services.Sandboxes.ISandboxProvider>(sp => sp.GetRequiredService<Services.Sandboxes.MicrosandboxProvider>());
        services.AddHttpClient<Services.Sandboxes.MicrosandboxInstaller>(client => client.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddTransient<Services.Sandboxes.MicrosandboxSetup>();
        services.AddSingleton<Services.Sandboxes.MicrosandboxJobs>();
        services.AddHostedService(sp => sp.GetRequiredService<Services.Sandboxes.MicrosandboxJobs>());
        services.AddSingleton<Services.Sandboxes.ISandboxProvider, Services.Sandboxes.DockerSandboxProvider>();
        services.AddSingleton<Services.Sandboxes.SandboxService>();
        services.AddSingleton<Services.Coding.IAgentSandbox, Services.Coding.ProjectChecks>();
        services.AddSingleton<Services.Coding.CodingFlow>();
        services.AddHostedService<Services.Coding.CodingWorker>();
        services.AddSingleton<Services.VideoWorkflow.ISceneDirectorAdvisor, Services.VideoWorkflow.OllamaDirectorAdvisor>();
        services.AddSingleton<Services.VideoWorkflow.SceneVideoLoop>();
        services.AddHostedService<Services.VideoWorkflow.SceneVideoWorker>();

        var sessionStorePath = configuration.GetValue<string>("Agctor:SessionStorePath")
            ?? Path.Combine(AppContext.BaseDirectory, "data", $"agctor-sessions-{configuredMcpPort}.db");
        services.AddSingleton(new SessionMemoryOptions
        {
            RecentTurnWindow = configuration.GetValue<int?>("Agctor:SessionMemory:RecentTurnWindow") ?? 8,
            SummaryRefreshTurns = configuration.GetValue<int?>("Agctor:SessionMemory:SummaryRefreshTurns") ?? 12,
            MaxContextChars = configuration.GetValue<int?>("Agctor:SessionMemory:MaxContextChars") ?? 12000
        });
        services.AddSingleton<SqliteSessionStore>(_ => new SqliteSessionStore(sessionStorePath));
        services.AddSingleton<ISessionStore>(sp => sp.GetRequiredService<SqliteSessionStore>());
        services.AddSingleton<AgctorSDK.Core.ProjectMemory.Rag.IRagInspectionStore>(sp => sp.GetRequiredService<SqliteSessionStore>());
        // Replace the generic optional-dependency registration with an explicit host instance.
        // This guarantees that Playground retrieval and its inspector write to the same durable session store.
        services.AddSingleton<AgctorSDK.Core.ProjectMemory.Rag.RagContextService>(sp => new(
            sp.GetRequiredService<AgctorSDK.Core.Rag.IRagProviderAdapterFactory>(),
            sp.GetRequiredService<AgctorSDK.Core.ProjectMemory.Rag.IRagInspectionStore>(),
            sp.GetService<AgctorSDK.Core.Utils.ActivityTracking.IActivityTracker>()));
        var traceStorePath = configuration.GetValue<string>("Agctor:TraceStorePath")
            ?? Path.Combine(AppContext.BaseDirectory, "data", $"agctor-traces-{configuredMcpPort}.db");
        services.AddSingleton<ITraceTimelineStore>(_ => new SqliteTraceTimelineStore(traceStorePath));
        services.AddSingleton<ISessionContextComposer, SessionContextComposer>();
        services.AddSingleton<Services.Rag.RagMigrationService>(sp => new(
            sp.GetRequiredService<AgctorSDK.Core.Rag.IRagProviderAdapterFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<AgctorSDK.Core.ProjectMemory.ProjectMemoryAgentOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<AgctorSDK.Core.Rag.RagOptions>>(),
            sp.GetRequiredService<IScenarioCatalog>(), sessionStorePath + ".rag-migrations"));
        services.AddHostedService(sp => sp.GetRequiredService<Services.Rag.RagMigrationService>());


        services.Configure<ScenarioCatalogOptions>(configuration.GetSection("Agctor:Scenarios"));
        services.AddSingleton<IScenarioCatalog, JsonScenarioCatalog>();
        // After catalog: topology can seed audioEnabled from the legacy admission flow on first read.
        services.AddSingleton<Services.VideoWorkflow.ISceneVideoTopologyCatalog, Services.VideoWorkflow.SceneVideoTopologyCatalog>();
        services.AddSingleton<Services.VideoWorkflow.SceneVideoScenario>();
        services.AddSingleton<Services.Stage3DWorkflow.SceneStage3DScenario>();
        services.AddSingleton<IScenarioFactory, ScenarioFactory>();
        services.AddSingleton<ICurrentScenarioStore, CurrentScenarioStore>();
        services.AddSingleton<IScenarioApplicationService, ScenarioApplicationService>();
        services.AddSingleton<IProjectMemoryPersonaLlmRunner, ProjectMemoryPersonaLlmRunner>();
        services.AddSingleton<IScenarioFlowPersonaLlmRunner, ScenarioFlowPersonaLlmRunner>();
        services.AddSingleton<PlaygroundStyleRefreshService>();
        services.AddSingleton<IScenarioFlowRouterLlmService, ScenarioFlowRouterLlmService>();
        services.AddSingleton<IScenarioFlowRuntimeStore, ScenarioFlowRuntimeStore>();
        services.AddSingleton<IScenarioFlowSegmentExecutor, ScenarioFlowSegmentExecutor>();
        services.Configure<ScenarioFlowHostOptions>(configuration.GetSection("Agctor:ScenarioFlow"));
        services.AddSingleton<IScenarioFlowRuntimeOrchestrator, ScenarioFlowRuntimeOrchestrator>();
        services.AddSingleton<IScenarioFlowDomainEventPublisher, ScenarioFlowDomainEventPublisher>();
        services.AddSingleton<PlaygroundScenarioFlowV2Runner>();
        services.AddSingleton<IScenarioFlowExecutionService, ScenarioFlowExecutionService>();
        services.AddSingleton<IAgentTypeEnablementService, AgentTypeEnablementService>();
        services.AddSingleton<VisualTranscriptEnricher>();
        services.AddSingleton<VisualPlaygroundAttachmentService>();
        services.AddSingleton<VisualPlaygroundStreamExtractService>();
        services.AddSingleton<GenericInboxVisualEnricher>();
        services.AddSingleton<VisualIngestToolBridge>();
        services.AddSingleton<VisualExtractToolBridge>();
        services.AddSingleton<PlaygroundFocusPostHook>();
        services.AddSingleton<IHostConfigurationService, HostConfigurationService>();
        services.AddSingleton<IUserRuntimeSettingsService, UserRuntimeSettingsService>();
        services.AddSingleton<IActorRuntimeDockerService, ActorRuntimeDockerService>();
        services.AddSingleton<IRagProviderDockerService, RagProviderDockerService>();
        services.AddSingleton<IUserRagSettingsService, UserRagSettingsService>();
        services.AddSingleton<ITerminalCommandService, TerminalCommandService>();
        services.AddSingleton<IActorRuntimeSwitchService, ActorRuntimeSwitchService>();
        services.AddSingleton<IRuntimeDashboardService, RuntimeDashboardService>();
        services.AddSingleton<IRagProvidersDashboardService, RagProvidersDashboardService>();
        services.AddSingleton<AgctorSDK.Core.Interfaces.IAgentDetailProvider, Services.AgentDetailProviders.LLMAgentDetailProvider>();
        services.AddSingleton<AgctorSDK.Core.Interfaces.IAgentDetailProvider, Services.AgentDetailProviders.CoderAgentDetailProvider>();
        services.AddSingleton<AgctorSDK.Core.Interfaces.IAgentDetailProviderRegistry, AgentDetailProviderRegistry>();
        services.AddSingleton<ICodeGraphContextAccessor, CodeGraphContextAccessor>();
        services.AddSingleton<McpListener>();
        services.AddSingleton<McpEndpointInfo>();

        return services;
    }
}
