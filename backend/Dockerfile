FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY global.json CanopyLedger.sln ./
COPY backend/Canopy.Core/Canopy.Core.csproj backend/Canopy.Core/
COPY backend/Canopy.Functions/Canopy.Functions.csproj backend/Canopy.Functions/
COPY backend/Canopy.Tests/Canopy.Tests.csproj backend/Canopy.Tests/
RUN dotnet restore backend/Canopy.Functions/Canopy.Functions.csproj -r linux-x64

COPY backend/Canopy.Core/ backend/Canopy.Core/
COPY backend/Canopy.Functions/ backend/Canopy.Functions/
RUN dotnet publish backend/Canopy.Functions/Canopy.Functions.csproj \
    -c Release \
    -r linux-x64 \
    --self-contained false \
    -o /home/site/wwwroot

FROM mcr.microsoft.com/azure-functions/dotnet-isolated:4-dotnet-isolated10.0
ENV AzureWebJobsScriptRoot=/home/site/wwwroot \
    AzureFunctionsJobHost__Logging__Console__IsEnabled=true \
    FUNCTIONS_WORKER_RUNTIME=dotnet-isolated \
    CANOPY_DB=/data/canopy.sqlite

RUN mkdir -p /data
COPY --from=build /home/site/wwwroot /home/site/wwwroot

EXPOSE 80

HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS http://127.0.0.1:80/api/health || exit 1
