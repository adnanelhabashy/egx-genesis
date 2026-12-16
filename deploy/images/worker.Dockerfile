# The worker: Elsa, the outbox and every background job (ADR-0001). Build context: the repository root.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /src
COPY src/ src/
COPY samples/ samples/
RUN dotnet publish src/EgxGenesis.Worker/EgxGenesis.Worker.csproj -c Release -o /app --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5 AS runtime
WORKDIR /app
COPY --from=build /app ./
COPY docker/postgres/migrations/ /app/migrations/
USER app
ENV DOTNET_EnableDiagnostics=0
ENTRYPOINT ["dotnet", "EgxGenesis.Worker.dll"]
