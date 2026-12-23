FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props global.json ./
COPY src/LLMGateway/LLMGateway.csproj src/LLMGateway/
COPY src/LLMGateway.Data/LLMGateway.Data.csproj src/LLMGateway.Data/
COPY src/LLMGateway.Models/LLMGateway.Models.csproj src/LLMGateway.Models/
RUN dotnet restore src/LLMGateway/LLMGateway.csproj
COPY src/ src/
RUN dotnet publish src/LLMGateway/LLMGateway.csproj --no-restore -c Release -o /out \
    -p:UseAppHost=false -p:DebugType=None

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
RUN install -d -m 0700 -o app -g app /data
COPY --from=build /out/ ./
ENV ASPNETCORE_URLS=http://+:8080 \
    Gateway__DatabasePath=/data/gateway.db \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=15s --timeout=4s --start-period=5s --retries=3 \
    CMD ["bash", "-ec", "exec 3<>/dev/tcp/127.0.0.1/8080; printf 'GET /health HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3; read -r proto status rest <&3; test \"$status\" = 200"]
ENTRYPOINT ["dotnet", "LLMGateway.dll"]
