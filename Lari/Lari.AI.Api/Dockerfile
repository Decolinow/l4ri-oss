ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src

# Build from the community repository root so all framework project references resolve
# from this repository only.
COPY . .
RUN dotnet restore Lari/Lari.AI.Api/Lari.AI.Api.csproj
RUN dotnet publish Lari/Lari.AI.Api/Lari.AI.Api.csproj \
    --configuration Release \
    --no-restore \
    --output /out \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS final
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
COPY --from=build --chown=$APP_UID:$APP_UID /out/ .
# Writable data directory for the read-only container: chat files, long messages and the agent workspace live here (mount a volume on it).
RUN mkdir -p /var/lib/lari/storage /var/lib/lari/workspace && chown -R $APP_UID:$APP_UID /var/lib/lari
USER $APP_UID
ENTRYPOINT ["dotnet", "Lari.AI.Api.dll"]
