# Odoo Accounting MCP: the hosted (HTTP) server. Run it behind a TLS-terminating reverse proxy.
# Build context: the repository root.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props OdooMcp.slnx ./
COPY src/OdooMcp/OdooMcp.csproj src/OdooMcp/
COPY tests/OdooMcp.Tests/OdooMcp.Tests.csproj tests/OdooMcp.Tests/
RUN dotnet restore OdooMcp.slnx
COPY . .
RUN dotnet build OdooMcp.slnx -c Release --no-restore

# The image is published FROM this stage, so BuildKit cannot skip it: a failing test fails the
# build, and nothing is pushed or deployed.
FROM build AS test
RUN dotnet test OdooMcp.slnx -c Release --no-build

FROM test AS publish
RUN dotnet publish src/OdooMcp/OdooMcp.csproj -c Release --no-build -o /app

# Alpine for busybox wget, which the compose healthcheck uses against /health.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime
WORKDIR /app
COPY --from=publish /app .
ENV MCP_TRANSPORT=http \
    ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "OdooMcp.dll"]
