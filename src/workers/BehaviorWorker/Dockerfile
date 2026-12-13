# Build context: the repository root (see docker-compose.yml), because the worker references src/shared.

# Build stage: restore and publish using the full .NET SDK image.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore first (cached as long as the project files do not change).
COPY src/shared/RideHailing.Shared/RideHailing.Shared.csproj src/shared/RideHailing.Shared/
COPY src/shared/RideHailing.Shared.Aws/RideHailing.Shared.Aws.csproj src/shared/RideHailing.Shared.Aws/
COPY src/workers/BehaviorWorker/BehaviorWorker.csproj src/workers/BehaviorWorker/
RUN dotnet restore src/workers/BehaviorWorker/BehaviorWorker.csproj
COPY src/shared/ src/shared/
COPY src/workers/BehaviorWorker/ src/workers/BehaviorWorker/
RUN dotnet publish src/workers/BehaviorWorker/BehaviorWorker.csproj -c Release -o /app/publish --no-restore

# Runtime stage. The aspnet image (not just "runtime"), because the shared library references ASP.NET Core.
# Debian-based: includes the time zone database (Europe/Amsterdam for the time-of-day bands).
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "BehaviorWorker.dll"]
