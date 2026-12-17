# The Elsa Studio host (Development/Test only, ADR-0035) with the Telerik report designer
# (ADR-0051). Build context: the repository root.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /src
# Telerik packages come from TELERIK_MIRROR when set. The licence and NuGet credentials are
# BuildKit secrets, never ARG or ENV, and are used only by this layer.
ARG TELERIK_MIRROR
COPY src/ src/
COPY samples/ samples/
RUN --mount=type=secret,id=telerik_license \
    --mount=type=secret,id=telerik_nuget_password \
    --mount=type=secret,id=telerik_nuget_user \
    set -eu; \
    if [ -s /run/secrets/telerik_license ]; then export TELERIK_LICENSE="$(cat /run/secrets/telerik_license)"; fi; \
    if [ -n "${TELERIK_MIRROR:-}" ]; then \
        cfg=$(mktemp); \
        trap 'rm -f "$cfg"' 0; \
        printf '%s\n' '<?xml version="1.0" encoding="utf-8"?>' '<configuration><packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>' > "$cfg"; \
        user=""; \
        if [ -s /run/secrets/telerik_nuget_user ]; then user=$(cat /run/secrets/telerik_nuget_user); fi; \
        dotnet nuget add source "$TELERIK_MIRROR" --name telerik --configfile "$cfg" \
            --username "$user" --password "$(cat /run/secrets/telerik_nuget_password)" \
            --store-password-in-clear-text >/dev/null; \
        dotnet restore src/EgxGenesis.StudioHost/EgxGenesis.StudioHost.csproj --configfile "$cfg" --nologo; \
        dotnet publish src/EgxGenesis.StudioHost/EgxGenesis.StudioHost.csproj -c Release -o /app --no-restore --nologo; \
    else \
        dotnet publish src/EgxGenesis.StudioHost/EgxGenesis.StudioHost.csproj -c Release -o /app --nologo; \
    fi

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5 AS runtime
WORKDIR /app
COPY --from=build /app ./
# The image's unprivileged account (uid 1654); nothing in the Studio host needs root.
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
ENTRYPOINT ["dotnet", "EgxGenesis.StudioHost.dll"]
