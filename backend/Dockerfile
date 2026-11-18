FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY Tessera.Api.csproj ./
RUN dotnet restore Tessera.Api.csproj

COPY . ./
RUN dotnet publish Tessera.Api.csproj -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data \
    && chown -R app:app /data /app

COPY --from=build --chown=app:app /app/publish ./

ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://0.0.0.0:5080
ENV TESSERA_DB_PATH=/data/tessera.db

USER app
EXPOSE 5080

HEALTHCHECK --interval=10s --timeout=5s --retries=12 --start-period=20s \
  CMD curl -sf http://localhost:5080/health || exit 1

ENTRYPOINT ["dotnet", "/app/Tessera.Api.dll"]
