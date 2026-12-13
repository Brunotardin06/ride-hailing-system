# Build context: the repository root (see docker-compose.yml), because the worker references src/shared.

# Build stage: restore and publish using the full .NET SDK image.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore first (cached as long as the project files do not change).
COPY src/shared/RideHailing.Shared/RideHailing.Shared.csproj src/shared/RideHailing.Shared/
COPY src/workers/LocationWorker/LocationWorker.csproj src/workers/LocationWorker/
RUN dotnet restore src/workers/LocationWorker/LocationWorker.csproj
COPY src/shared/ src/shared/
COPY src/workers/LocationWorker/ src/workers/LocationWorker/
RUN dotnet publish src/workers/LocationWorker/LocationWorker.csproj -c Release -o /app/publish --no-restore

# Runtime stage. The aspnet image (not just "runtime"), because the shared library references ASP.NET Core.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "LocationWorker.dll"]
