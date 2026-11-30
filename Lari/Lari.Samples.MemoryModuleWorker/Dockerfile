# Dockerfile for the distributed demo memory worker (Lari.Samples.MemoryModuleWorker).
# Build context: repository root.
# Port 5000 is gRPC over cleartext HTTP/2 for this local sample. The worker holds no system-of-record
# connection string at all — the distribution contract §3.1.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish "Lari/Lari.Samples.MemoryModuleWorker/Lari.Samples.MemoryModuleWorker.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
EXPOSE 5000
ENV Lari__HttpPort=8080
ENV Lari__GrpcHttp2Port=5000
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Lari.Samples.MemoryModuleWorker.dll"]
