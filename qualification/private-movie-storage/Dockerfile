FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY apps/api/ apps/api/
COPY qualification/private-movie-storage/ qualification/private-movie-storage/
RUN dotnet publish qualification/private-movie-storage/Taslim.PrivateMovieQualification.csproj \
    --configuration Release \
    --output /out \
    --nologo \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
RUN apt-get update \
    && apt-get install -y --no-install-recommends postgresql ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && if ! getent group qualification >/dev/null; then groupadd --system qualification; fi \
    && if ! getent passwd qualification >/dev/null; then useradd --system --gid qualification --home-dir /app --no-create-home qualification; fi
COPY --from=build /out/ ./
COPY qualification/private-movie-storage/entrypoint.sh /app/entrypoint.sh
RUN chmod 0555 /app/entrypoint.sh \
    && chown -R qualification:qualification /app
ENV ASPNETCORE_ENVIRONMENT=Qualification \
    ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_NOLOGO=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=true \
    Logging__LogLevel__Default=Critical
EXPOSE 8080
USER qualification
ENTRYPOINT ["/app/entrypoint.sh"]
