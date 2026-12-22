# Docker phase (odd/tasks/docker-phase.md D3). Images pinned as tag@digest (docs/docker-phase.md).
# Chiseled ASP.NET Core runtime (sheet section 9): no shell, no package manager, non-root.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# READY_TO_RUN=false builds the JIT variant for the startup comparison (D6, docs/docker-phase.md).
ARG READY_TO_RUN=true
# Restore layer: only the project and package files, so a source-only change reuses the packages.
COPY global.json Directory.Build.props Directory.Packages.props dotnet-tools.json ./
COPY src/Aforo.Domain/Aforo.Domain.csproj src/Aforo.Domain/
COPY src/Aforo.Infrastructure/Aforo.Infrastructure.csproj src/Aforo.Infrastructure/
COPY src/Aforo.Api/Aforo.Api.csproj src/Aforo.Api/
RUN dotnet restore src/Aforo.Api -r linux-x64 -p:PublishReadyToRun=${READY_TO_RUN} \
 && dotnet tool restore
COPY . .
RUN dotnet publish src/Aforo.Api -c Release -r linux-x64 --self-contained false --no-restore \
      -p:PublishReadyToRun=${READY_TO_RUN} -o /out \
 && dotnet tool run dotnet-ef migrations bundle --context SqlServerAforoDb --project src/Aforo.Infrastructure \
      --startup-project src/Aforo.Infrastructure -r linux-x64 -o /out/efbundle

# -extra: ICU and tzdata; SqlClient refuses globalization-invariant mode (docs/docker-phase.md, E019).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8
WORKDIR /app
COPY --from=build /out .
ENV AFORO_ADDR=0.0.0.0 AFORO_PORT=8080 DOTNET_gcServer=1
EXPOSE 8080
USER app
# Exec form (no shell in the image): /readyz is 200 only after the warm-up (ADR 0008); Trivy DS-0026.
HEALTHCHECK --interval=5s --timeout=5s --start-period=10s --start-interval=1s --retries=30 CMD ["./aforo", "healthcheck"]
ENTRYPOINT ["./aforo"]
