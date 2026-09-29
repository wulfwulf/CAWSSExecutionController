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

# ASP.NET Core runtime, since Execution Controller hosts a REST API (contracts.md).
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "ExecutionController.dll"]
