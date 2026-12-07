# Imagen del relay de SageConnected. Construir desde la raíz del repositorio:
#   docker build -f src/Relay/Dockerfile -t sageconnected-relay:latest .

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
# Versión del relay (la fija el flujo de publicación a partir de la etiqueta vX.Y.Z).
ARG VERSION=1.0.0
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props nuget.config global.json ./
COPY src/Tunnel.Protocol/ src/Tunnel.Protocol/
COPY src/Relay/ src/Relay/
RUN dotnet publish src/Relay/Relay.csproj -c Release -o /app --no-self-contained -p:Version=${VERSION}

FROM mcr.microsoft.com/dotnet/aspnet:8.0
ARG VERSION=1.0.0
LABEL org.opencontainers.image.title="SageConnected Relay" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.vendor="Adding" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
COPY --from=build /app ./
RUN mkdir -p /data && chown app:app /data
VOLUME ["/data"]
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=0
# Usuario sin privilegios incluido en la imagen base de .NET 8.
USER app
EXPOSE 8080 8081 8082
HEALTHCHECK --interval=30s --timeout=5s --retries=3 CMD ["dotnet", "SageConnectedRelay.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "SageConnectedRelay.dll"]
