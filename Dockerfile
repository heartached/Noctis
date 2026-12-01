# noctis-server: headless Noctis (OpenSubsonic API + library scanner + device sync).
#
#   docker build -t noctis-server .
#   docker run -d --name noctis -p 4747:4747 \
#     -v /path/to/music:/music:ro -v noctis-data:/data noctis-server
#   docker exec -it -u app noctis /app/noctis-server user add alice
#
# The server runs as the unprivileged "app" user, never as root (run `docker exec`
# with -u app as above, so files it writes stay that user's).
#
# The container speaks plain HTTP on 4747 (NOCTIS_TLS=0), so an existing TLS reverse
# proxy in front keeps working: without one, passwords cross that port in clear text
# (the startup log says so). Set NOCTIS_TLS=1 to have it use its own self-signed
# certificate instead (the fingerprint is printed at start; pin it in the client).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY src/Noctis.Core/Noctis.Core.csproj src/Noctis.Core/
COPY src/Noctis.Core.Server/Noctis.Core.Server.csproj src/Noctis.Core.Server/
COPY src/Noctis.Server/Noctis.Server.csproj src/Noctis.Server/
RUN dotnet restore src/Noctis.Server/Noctis.Server.csproj -a "$TARGETARCH"
COPY src/Noctis.Core/ src/Noctis.Core/
COPY src/Noctis.Core.Server/ src/Noctis.Core.Server/
COPY src/Noctis.Server/ src/Noctis.Server/
RUN dotnet publish src/Noctis.Server/Noctis.Server.csproj -c Release -a "$TARGETARCH" \
      --no-restore --self-contained false -p:PublishReadyToRun=false -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# The server runs as the image's unprivileged "app" user; the entrypoint hands a data volume an
# earlier (root) image wrote to that user first. See packaging/docker/entrypoint.sh.
COPY --chmod=755 packaging/docker/entrypoint.sh /usr/local/bin/noctis-entrypoint
ENV NOCTIS_DATA_DIR=/data \
    NOCTIS_MUSIC=/music \
    NOCTIS_PORT=4747 \
    NOCTIS_TLS=0 \
    DOTNET_gcServer=0
VOLUME ["/data", "/music"]
EXPOSE 4747
ENTRYPOINT ["/usr/local/bin/noctis-entrypoint"]
CMD ["serve"]
