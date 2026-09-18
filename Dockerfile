# Build context is the repo root (see docker-compose*.yml), so both src/ExecutionController and
# the vendored src/Contracts are visible to COPY.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/Contracts/Contracts.csproj src/Contracts/
COPY src/ExecutionController/ExecutionController.csproj src/ExecutionController/
RUN dotnet restore src/ExecutionController/ExecutionController.csproj

COPY src/Contracts/ src/Contracts/
COPY src/ExecutionController/ src/ExecutionController/
RUN dotnet publish src/ExecutionController/ExecutionController.csproj -c Release -o /app/publish --no-restore

# Microsoft.NET.Sdk.Web (C4-diagram revision, 15/09/2026): Execution Controller hosts its own small
# REST API (contracts.md) alongside the outgoing WebSocket client, so it needs the ASP.NET Core shared
# framework, not just the plain runtime image.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "ExecutionController.dll"]
