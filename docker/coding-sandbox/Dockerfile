# Build from a reviewed AGCTOR revision. Only dependency manifests enter restore.
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS net8
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS sdk
COPY --from=net8 /usr/share/dotnet/shared/ /usr/share/dotnet/shared/
ENV NUGET_PACKAGES=/opt/agctor/nuget \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
RUN git --version && tar --version && dotnet --list-runtimes

FROM sdk AS restore
WORKDIR /manifests
COPY Agctor.sln Directory.Build.props Directory.Build.targets global.json ./
COPY Agctor.A2A.Tests/Agctor.A2A.Tests.csproj Agctor.A2A.Tests/
COPY Agctor.A2A/Agctor.A2A.csproj Agctor.A2A/
COPY AgctorCLI/AgctorCLI.csproj AgctorCLI/
COPY AgctorSDK.Agents/AgctorSDK.Agents.csproj AgctorSDK.Agents/
COPY AgctorSDK.CodeGraph.Tests/AgctorSDK.CodeGraph.Tests.csproj AgctorSDK.CodeGraph.Tests/
COPY AgctorSDK.CodeGraph/AgctorSDK.CodeGraph.csproj AgctorSDK.CodeGraph/
COPY AgctorSDK.Core.IntegrationTests/AgctorSDK.Core.IntegrationTests.csproj AgctorSDK.Core.IntegrationTests/
COPY AgctorSDK.Core.Tests/AgctorSDK.Core.Tests.csproj AgctorSDK.Core.Tests/
COPY AgctorSDK.Core/AgctorSDK.Core.csproj AgctorSDK.Core/
COPY AgctorSDK.Extensions/AgctorSDK.Extensions.csproj AgctorSDK.Extensions/
COPY AgctorSDK.Host.IntegrationTests/AgctorSDK.Host.IntegrationTests.csproj AgctorSDK.Host.IntegrationTests/
COPY AgctorSDK.Host/AgctorSDK.Host.csproj AgctorSDK.Host/
COPY AgctorSDK.Orleans.Contracts/AgctorSDK.Orleans.Contracts.csproj AgctorSDK.Orleans.Contracts/
COPY AgctorSDK.OrleansSilo/AgctorSDK.OrleansSilo.csproj AgctorSDK.OrleansSilo/
COPY AgctorSDK.Tools/AgctorSDK.Tools.csproj AgctorSDK.Tools/
RUN dotnet restore Agctor.sln -p:NuGetAudit=false && chmod -R a+rX "$NUGET_PACKAGES"

FROM sdk
COPY --from=restore /opt/agctor/nuget/ /opt/agctor/nuget/
USER 65534:65534
WORKDIR /tmp
