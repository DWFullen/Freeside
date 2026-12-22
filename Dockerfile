# syntax=docker/dockerfile:1.12
# Freeside web and worker images (#40, AGENTS.md §7.4).
#   docker build --target web    -t freeside-web .
#   docker build --target worker -t freeside-worker .
# Base images are pinned as tag@digest in the FROM lines, where Dependabot
# (docker) can update them.
# Both run as the chiseled images' non-root `app` user, with no shell or
# package manager in the final image.

FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

# Restore first, from the lock files only, so the layer is cached until a
# dependency changes. --locked-mode fails if a lock file is out of date.
COPY .editorconfig global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/Freeside.Core/Freeside.Core.csproj src/Freeside.Core/packages.lock.json src/Freeside.Core/
COPY src/Freeside.Infrastructure/Freeside.Infrastructure.csproj src/Freeside.Infrastructure/packages.lock.json src/Freeside.Infrastructure/
COPY src/Freeside.Web/Freeside.Web.csproj src/Freeside.Web/packages.lock.json src/Freeside.Web/
COPY src/Freeside.Worker/Freeside.Worker.csproj src/Freeside.Worker/packages.lock.json src/Freeside.Worker/
RUN dotnet restore src/Freeside.Web/Freeside.Web.csproj --locked-mode \
 && dotnet restore src/Freeside.Worker/Freeside.Worker.csproj --locked-mode

COPY src/ src/
# Deterministic, path-mapped builds (ContinuousIntegrationBuild) so the same
# commit gives the same assemblies.
RUN dotnet publish src/Freeside.Web/Freeside.Web.csproj -c Release --no-restore -o /out/web \
      -p:ContinuousIntegrationBuild=true -p:UseAppHost=false \
 && dotnet publish src/Freeside.Worker/Freeside.Worker.csproj -c Release --no-restore -o /out/worker \
      -p:ContinuousIntegrationBuild=true -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8 AS runtime-base
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_EnableDiagnostics=0 \
    ASPNETCORE_HTTP_PORTS=8080
WORKDIR /app
USER $APP_UID

FROM runtime-base AS worker
LABEL org.opencontainers.image.title="freeside-worker" \
      org.opencontainers.image.source="https://github.com/DWFullen/Freeside" \
      org.opencontainers.image.licenses="NOASSERTION"
COPY --from=build --chown=root:root --chmod=0555 /out/worker/ /app/
ENTRYPOINT ["dotnet", "/app/Freeside.Worker.dll"]

FROM runtime-base AS web
LABEL org.opencontainers.image.title="freeside-web" \
      org.opencontainers.image.source="https://github.com/DWFullen/Freeside" \
      org.opencontainers.image.licenses="NOASSERTION"
COPY --from=build --chown=root:root --chmod=0555 /out/web/ /app/
EXPOSE 8080
ENTRYPOINT ["dotnet", "/app/Freeside.Web.dll"]
