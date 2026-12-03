FROM mcr.microsoft.com/dotnet/sdk:8.0
WORKDIR /src
COPY apps/api/ apps/api/
COPY apps/api.Tests/ apps/api.Tests/
COPY qualification/clip-network-check/ qualification/clip-network-check/
RUN apt-get update && apt-get install -y --no-install-recommends python3 && rm -rf /var/lib/apt/lists/*
RUN cp qualification/clip-network-check/SocketFactory.cs apps/api.Tests/ && \
    sed -i 's/public sealed class MovieClipCollisionApiFactory/public sealed partial class MovieClipCollisionApiFactory/;s/factory.CreateClient()/factory.OpenSocket()/g' apps/api.Tests/MovieStudioConcurrentIdempotencyTests.cs && \
    dotnet build apps/api.Tests/Taslim.Api.Tests.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:RunAnalyzers=false
ENV Database__ApplyMigrations=false DOTNET_PROCESSOR_COUNT=2 DOTNET_NOLOGO=true DOTNET_CLI_TELEMETRY_OPTOUT=true
ENTRYPOINT ["sh", "/src/qualification/clip-network-check/run.sh"]
