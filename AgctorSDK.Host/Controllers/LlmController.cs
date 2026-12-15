using AgctorSDK.Host.Services.Models;
using AgctorSDK.Core.Agents;
using AgctorSDK.Core.Ollama;
using AgctorSDK.Host.Models;
using AgctorSDK.Host.Services;
using Microsoft.AspNetCore.Mvc;

namespace AgctorSDK.Host.Controllers;

/// <summary>
/// Dashboard and companion APIs for listing Ollama models and hot-swapping host/model settings at runtime (PRD-015).
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Produces("application/json")]
public class LlmController : ControllerBase
{
    private readonly IOllamaModelCatalog _catalog;
    private readonly ILlmUserSettingsService _userSettings;
    private readonly ILogger<LlmController> _logger;

    public LlmController(
        IOllamaModelCatalog catalog,
        ILlmUserSettingsService userSettings,
        ILogger<LlmController> logger)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _userSettings = userSettings ?? throw new ArgumentNullException(nameof(userSettings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Lists models from Ollama <c>/api/tags</c> for the configured base URL.</summary>
    [HttpGet("models")]
    [ProducesResponseType(typeof(LlmModelsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<LlmModelsResponse>> GetModels(CancellationToken cancellationToken = default)
    {
        try
        {
            var items = await _catalog.ListLocalModelsAsync(cancellationToken).ConfigureAwait(false);
            var dto = new LlmModelsResponse
            {
                Models = items.Select(MapModelDto).ToList()
            };
            return Ok(dto);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list Ollama models");
            return StatusCode(502, new ErrorResponse
            {
                Code = "OLLAMA_UNREACHABLE",
                Message = "Could not reach Ollama at the configured URL. Ensure Ollama is running and Agctor:LLM:OllamaApiUrl is correct."
            });
        }
    }

    /// <summary>Returns current runtime Ollama URL, active language/vision models, running models (<c>/api/ps</c>), and installed models (<c>/api/tags</c>).</summary>
    [HttpGet("runtime")]
    [ProducesResponseType(typeof(LlmRuntimeStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<LlmRuntimeStatusResponse>> GetRuntime(CancellationToken cancellationToken = default)
    {
        return Ok(await BuildRuntimeStatusAsync(warning: null, cancellationToken).ConfigureAwait(false));
    }

    // An explicit dashboard host switch can replace the current Cynelo bridge.
    [HttpPut("/api/ollama/application"), LocalDashboard]
    public Task<ActionResult<LlmRuntimeStatusResponse>> SetApplication(
        OllamaChoice choice, [FromServices] OllamaServers servers, CancellationToken ct)
    {
        OllamaServers.ValidateChoice(choice);
        var server = servers.RememberApplicationSwitch(choice.ServerId);
        return PutRuntime(new UpdateLlmRuntimeRequest
        {
            OllamaApiUrl = server.Url, DefaultModel = choice.Model, PreserveBridgeUrl = false
        }, ct);
    }

    /// <summary>Hot-swaps Ollama host URL, default language model, and/or vision model in memory and persists without reboot.</summary>
    [HttpPut("runtime")]
    [ProducesResponseType(typeof(LlmRuntimeStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<LlmRuntimeStatusResponse>> PutRuntime(
        [FromBody] UpdateLlmRuntimeRequest? body,
        CancellationToken cancellationToken = default)
    {
        if (body == null)
        {
            return BadRequest(new ErrorResponse
            {
                Code = "INVALID_RUNTIME_SETTINGS",
                Message = "Request body is required."
            });
        }

        var currentUrl = LLMAgent.GetConfiguredOllamaApiUrl().TrimEnd('/');
        string? updatedUrlToPersist = null;
        var nextUrl = currentUrl;

        if (!string.IsNullOrWhiteSpace(body.OllamaApiUrl))
        {
            var rawUrl = body.OllamaApiUrl.Trim();
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") ||
                string.IsNullOrWhiteSpace(uri.Host) ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment))
            {
                return BadRequest(new ErrorResponse
                {
                    Code = "INVALID_OLLAMA_URL",
                    Message = "Provide a valid http:// or https:// Ollama base URL."
                });
            }

            var normalizedUrl = uri.AbsoluteUri.TrimEnd('/');
            var usesCyneloBridge = body.PreserveBridgeUrl &&
                currentUrl.EndsWith("/ollama", StringComparison.OrdinalIgnoreCase);
            if (!usesCyneloBridge)
            {
                nextUrl = normalizedUrl;
                updatedUrlToPersist = normalizedUrl;
            }
        }

        var currentDefaultModel = LLMAgent.GetConfiguredDefaultModel();
        var nextDefaultModel = string.IsNullOrWhiteSpace(body.DefaultModel)
            ? currentDefaultModel
            : body.DefaultModel.Trim();
        var persistDefaultModel = string.IsNullOrWhiteSpace(body.DefaultModel) ? null : nextDefaultModel;

        LLMAgent.ConfigureDefaults(nextUrl, nextDefaultModel);

        string? persistVisionModel = null;
        if (!string.IsNullOrWhiteSpace(body.VisionModel))
        {
            var nextVision = body.VisionModel.Trim();
            OllamaRuntimeConfiguration.ConfigureVision(
                nextVision,
                OllamaRuntimeConfiguration.GetVisionFallbackModels(),
                OllamaRuntimeConfiguration.GetVisionTimeoutSeconds());
            persistVisionModel = nextVision;
        }

        string? warning = null;
        IReadOnlyList<OllamaModelListItem> installed = Array.Empty<OllamaModelListItem>();
        IReadOnlyList<OllamaRunningModelItem> running = Array.Empty<OllamaRunningModelItem>();
        var reachable = false;

        try
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probe.CancelAfter(TimeSpan.FromSeconds(6));
            var installedTask = _catalog.ListLocalModelsAsync(probe.Token);
            var runningTask = _catalog.ListRunningModelsAsync(probe.Token);
            await Task.WhenAll(installedTask, runningTask).ConfigureAwait(false);
            installed = await installedTask.ConfigureAwait(false);
            running = await runningTask.ConfigureAwait(false);
            reachable = true;

            if (installed.Count > 0 && !installed.Any(m => string.Equals(m.Name, nextDefaultModel, StringComparison.OrdinalIgnoreCase)))
            {
                warning = $"Model '{nextDefaultModel}' was not found on {nextUrl}; the selection was applied anyway.";
            }

            // If no explicit visionModel was passed and the currently configured vision model does not exist on this host,
            // align visionModel with the active default model so Visual Critic does not 404 on remote/switched hosts.
            if (string.IsNullOrWhiteSpace(body.VisionModel) && installed.Count > 0)
            {
                var configuredVision = OllamaRuntimeConfiguration.GetVisionModel();
                if (!installed.Any(m => string.Equals(m.Name, configuredVision, StringComparison.OrdinalIgnoreCase)) &&
                    installed.Any(m => string.Equals(m.Name, nextDefaultModel, StringComparison.OrdinalIgnoreCase)))
                {
                    OllamaRuntimeConfiguration.ConfigureVision(
                        nextDefaultModel,
                        OllamaRuntimeConfiguration.GetVisionFallbackModels(),
                        OllamaRuntimeConfiguration.GetVisionTimeoutSeconds());
                    persistVisionModel = nextDefaultModel;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not query Ollama catalog after runtime settings update; settings still applied");
            warning = "Settings were applied in memory, but Ollama could not be reached at the configured address.";
        }

        await _userSettings.PersistRuntimeSettingsAsync(
                updatedUrlToPersist,
                persistDefaultModel,
                persistVisionModel,
                cancellationToken)
            .ConfigureAwait(false);

        return Ok(new LlmRuntimeStatusResponse
        {
            OllamaApiUrl = LLMAgent.GetConfiguredOllamaApiUrl(),
            DefaultModel = LLMAgent.GetConfiguredDefaultModel(),
            VisionModel = OllamaRuntimeConfiguration.GetVisionModel(),
            Reachable = reachable,
            Warning = warning,
            RunningModels = running.Select(MapRunningDto).ToList(),
            InstalledModels = installed.Select(MapModelDto).ToList()
        });
    }

    /// <summary>Installed models advertising native decision capability via Ollama /api/show.</summary>
    [HttpGet("decision-models")]
    public async Task<IActionResult> GetDecisionModels([FromServices] IOllamaDecisionClient decisions,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var names = await decisions.ListModelsAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { models = names.Select(name => new { name }) });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to discover Ollama decision models");
            return StatusCode(502, new ErrorResponse
            {
                Code = "DECISION_MODELS_UNAVAILABLE",
                Message = "Could not load decision models. Check the configured Ollama connection and refresh."
            });
        }
    }

    /// <summary>Persists <c>Agctor:LLM:DefaultModel</c> and applies it via <see cref="LLMAgent.ConfigureDefaults"/>.</summary>
    [HttpPut("default-model")]
    [ProducesResponseType(typeof(SetLlmDefaultModelResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SetLlmDefaultModelResponse>> PutDefaultModel(
        [FromBody] LlmDefaultModelRequest body,
        CancellationToken cancellationToken = default)
    {
        if (body == null || string.IsNullOrWhiteSpace(body.Model))
        {
            return BadRequest(new ErrorResponse
            {
                Code = "INVALID_MODEL",
                Message = "Model is required and must be non-empty."
            });
        }

        var normalized = body.Model.Trim();
        string? warning = null;
        try
        {
            var list = await _catalog.ListLocalModelsAsync(cancellationToken).ConfigureAwait(false);
            if (list.Count > 0 && !list.Any(m => string.Equals(m.Name, normalized, StringComparison.Ordinal)))
            {
                warning =
                    "Model was not found in the local Ollama catalog; the default was still applied. Pull the model or pick another name if generation fails.";
            }
        }
        catch (Exception ex)
        {
            // Ollama down: still persist and apply (PRD-015).
            _logger.LogDebug(ex, "Could not verify model against Ollama catalog; applying default anyway");
        }

        await _userSettings.PersistDefaultModelAsync(normalized, cancellationToken).ConfigureAwait(false);
        LLMAgent.ConfigureDefaults(LLMAgent.GetConfiguredOllamaApiUrl(), normalized);

        return Ok(new SetLlmDefaultModelResponse { Warning = warning });
    }

    private async Task<LlmRuntimeStatusResponse> BuildRuntimeStatusAsync(string? warning, CancellationToken ct)
    {
        try
        {
            var installedTask = _catalog.ListLocalModelsAsync(ct);
            var runningTask = _catalog.ListRunningModelsAsync(ct);
            await Task.WhenAll(installedTask, runningTask).ConfigureAwait(false);
            var installed = await installedTask.ConfigureAwait(false);
            var running = await runningTask.ConfigureAwait(false);
            return new LlmRuntimeStatusResponse
            {
                OllamaApiUrl = LLMAgent.GetConfiguredOllamaApiUrl(),
                DefaultModel = LLMAgent.GetConfiguredDefaultModel(),
                VisionModel = OllamaRuntimeConfiguration.GetVisionModel(),
                Reachable = true,
                Warning = warning,
                RunningModels = running.Select(MapRunningDto).ToList(),
                InstalledModels = installed.Select(MapModelDto).ToList()
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ollama unreachable when reading runtime status");
            return new LlmRuntimeStatusResponse
            {
                OllamaApiUrl = LLMAgent.GetConfiguredOllamaApiUrl(),
                DefaultModel = LLMAgent.GetConfiguredDefaultModel(),
                VisionModel = OllamaRuntimeConfiguration.GetVisionModel(),
                Reachable = false,
                Warning = warning ?? "Ollama could not be reached at the configured address."
            };
        }
    }

    private static LlmModelItemDto MapModelDto(OllamaModelListItem m) => new()
    {
        Name = m.Name,
        Size = m.Size,
        ModifiedAt = m.ModifiedAt,
        ParameterSize = m.ParameterSize,
        QuantizationLevel = m.QuantizationLevel,
        Family = m.Family,
        Families = m.Families
    };

    private static LlmRunningModelDto MapRunningDto(OllamaRunningModelItem m) => new()
    {
        Name = m.Name,
        Size = m.Size,
        SizeVram = m.SizeVram,
        ContextLength = m.ContextLength,
        ExpiresAt = m.ExpiresAt,
        ParameterSize = m.ParameterSize,
        QuantizationLevel = m.QuantizationLevel
    };
}
