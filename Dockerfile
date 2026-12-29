FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/Adapter.Host/Adapter.Host.csproj src/Adapter.Host/
RUN dotnet restore src/Adapter.Host/Adapter.Host.csproj -p:UseAppHost=false

# Adapter.Host links these three files, not the Core and Server projects.
COPY src/Adapter.Core/AdapterVersion.cs src/Adapter.Core/
COPY src/Adapter.Core/Proxy/UpstreamTarget.cs src/Adapter.Core/Proxy/
COPY src/Adapter.Server/Proxy/HostProtocol.cs src/Adapter.Server/Proxy/
COPY src/Adapter.Host/*.cs src/Adapter.Host/
RUN dotnet publish src/Adapter.Host/Adapter.Host.csproj -c Release --no-restore \
    --self-contained false -p:UseAppHost=false -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
WORKDIR /app
COPY --from=build /out/ ./
ENV DOTNET_EnableDiagnostics=0
USER $APP_UID
ENTRYPOINT ["dotnet", "AdapterHost.dll"]
