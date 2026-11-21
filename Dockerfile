# Docker phase (odd/tasks/docker-phase.md D3): not built yet; Docker waits for Miguel's go-ahead.
# Chiseled ASP.NET Core runtime (sheet section 9): no shell, no package manager, non-root.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Aforo.Api -c Release -r linux-x64 --self-contained false \
      -p:PublishReadyToRun=true -o /out \
 && dotnet tool restore \
 && dotnet tool run dotnet-ef migrations bundle --project src/Aforo.Infrastructure \
      --startup-project src/Aforo.Infrastructure -r linux-x64 -o /out/efbundle

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /out .
ENV AFORO_ADDR=0.0.0.0 AFORO_PORT=8080 DOTNET_gcServer=1
EXPOSE 8080
USER app
ENTRYPOINT ["./aforo"]
