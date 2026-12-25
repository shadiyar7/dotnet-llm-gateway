FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props LlmGateway.sln ./
COPY src/LlmGateway.Api/LlmGateway.Api.csproj src/LlmGateway.Api/
RUN dotnet restore src/LlmGateway.Api/LlmGateway.Api.csproj

COPY src/LlmGateway.Api/ src/LlmGateway.Api/
RUN dotnet publish src/LlmGateway.Api/LlmGateway.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production

RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

USER app
COPY --from=build /app/publish ./

EXPOSE 8080

HEALTHCHECK --interval=10s --timeout=5s --retries=5 \
  CMD curl -fsS http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "LlmGateway.Api.dll"]
