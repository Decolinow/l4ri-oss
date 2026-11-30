# Dockerfile for the distributed demo control plane (Lari.Samples.ControlPlaneHost).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish "Lari/Lari.Samples.ControlPlaneHost/Lari.Samples.ControlPlaneHost.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
EXPOSE 8080
EXPOSE 5000
ENV Lari__HttpPort=8080
ENV Lari__GrpcHttp2Port=5000
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Lari.Samples.ControlPlaneHost.dll"]
