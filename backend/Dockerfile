FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build

WORKDIR /src
COPY backend/Specter.Daemon.csproj backend/
RUN dotnet restore backend/Specter.Daemon.csproj

COPY backend/ backend/
RUN dotnet publish backend/Specter.Daemon.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data \
    && chown -R app:app /data

WORKDIR /app
COPY --from=build /app/publish ./

ENV ASPNETCORE_URLS=http://0.0.0.0:4400
ENV SPECTER_WIRETAP_DB=/data/specter_wiretap.db
ENV DOTNET_ENVIRONMENT=Production

USER app

EXPOSE 4400

HEALTHCHECK --interval=10s --timeout=5s --start-period=15s --retries=6 \
  CMD curl -fsS http://127.0.0.1:4400/health || exit 1

ENTRYPOINT ["dotnet", "Specter.Daemon.dll", "--serve"]
