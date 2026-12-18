# syntax=docker/dockerfile:1
# REOS-223: the image the regional stacks run (infra/modules/region, container port 6080, health check /healthz).
# Build from the repository root:  docker build -t releasemgmt:local .      (tools/build_image.py does the same and prints the steps)
# No secret is baked in: every credential, certificate and the database come in at run time (docs/RUNBOOK_OPERATIONS.md section 20).

# ---- 1. web: the React app. Vite writes to ../ReleaseMgmt.Api/wwwroot (vite.config.ts) and imports two token files from docs/ui.
FROM node:22-bookworm-slim AS web
WORKDIR /src/src/ReleaseMgmt.Web
COPY src/ReleaseMgmt.Web/package.json src/ReleaseMgmt.Web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/ReleaseMgmt.Web/ ./
COPY docs/ui/tokens.css docs/ui/redesign-tokens.json /src/docs/ui/
RUN npm run build

# ---- 2. publish: the .NET host. db/schema.sql and db/analytics.sql are embedded by ReleaseMgmt.Infrastructure.csproj.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS publish
WORKDIR /src
COPY ReleaseMgmt.sln ./
COPY src/ReleaseMgmt.Domain/ src/ReleaseMgmt.Domain/
COPY src/ReleaseMgmt.Infrastructure/ src/ReleaseMgmt.Infrastructure/
COPY src/ReleaseMgmt.Api/ src/ReleaseMgmt.Api/
COPY db/schema.sql db/analytics.sql db/
RUN dotnet restore src/ReleaseMgmt.Api/ReleaseMgmt.Api.csproj
COPY --from=web /src/src/ReleaseMgmt.Api/wwwroot/ src/ReleaseMgmt.Api/wwwroot/
RUN dotnet publish src/ReleaseMgmt.Api/ReleaseMgmt.Api.csproj -c Release --no-restore -o /out /p:UseAppHost=false

# ---- 3. runtime: non-root, no SDK. curl is for the health check only.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl \
 && rm -rf /var/lib/apt/lists/* \
 && groupadd --system --gid 10001 releasemgmt \
 && useradd --system --uid 10001 --gid releasemgmt --home-dir /app --shell /usr/sbin/nologin releasemgmt
WORKDIR /app
COPY --from=publish /out/ ./
# The expand-only migrator (docs/BLUE_GREEN.md section 4) reads <app>/db/upgrades by default; schema.sql ships beside it for the operator and the audit.
COPY db/upgrades/ db/upgrades/
COPY db/schema.sql db/schema.sql
# Mutable state lives under /app/data (database, backups, attachments, exports, key ring) and /app/logs: mount a volume on data in production.
RUN mkdir -p /app/data /app/logs && chown -R releasemgmt:releasemgmt /app/data /app/logs
ENV ASPNETCORE_URLS=http://+:6080 \
    DOTNET_EnableDiagnostics=0 \
    Db__Path=/app/data/releasemgmt.db \
    Backup__Directory=/app/data/backups
USER 10001:10001
EXPOSE 6080
VOLUME ["/app/data"]
HEALTHCHECK --interval=30s --timeout=5s --start-period=40s --retries=3 \
  CMD curl --fail --silent --show-error http://127.0.0.1:6080/healthz || exit 1
ENTRYPOINT ["dotnet", "ReleaseMgmt.Api.dll"]
