FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props global.json ./
COPY src/LLMGateway/LLMGateway.csproj src/LLMGateway/
COPY src/LLMGateway.Data/LLMGateway.Data.csproj src/LLMGateway.Data/
COPY src/LLMGateway.Models/LLMGateway.Models.csproj src/LLMGateway.Models/
COPY tools/bench/Bench.csproj tools/bench/
RUN dotnet --version && dotnet restore tools/bench --source https://api.nuget.org/v3/index.json
COPY src/ src/
COPY tools/bench/*.cs tools/bench/
RUN dotnet publish tools/bench --no-restore -c Release -o /out -p:UseAppHost=false -p:DebugType=None

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
ENV DOTNET_EnableDiagnostics=0
USER $APP_UID
ENTRYPOINT ["dotnet", "LLMGateway.Tests.dll"]
