# Stage 1: Build and prune the PostgreSQL Plugin
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS builder

WORKDIR /src
COPY Jellyfin.Plugin.Pgsql/Jellyfin.Plugin.Pgsql.csproj Jellyfin.Plugin.Pgsql/
RUN dotnet restore Jellyfin.Plugin.Pgsql/Jellyfin.Plugin.Pgsql.csproj

COPY Jellyfin.Plugin.Pgsql/ Jellyfin.Plugin.Pgsql/
RUN dotnet publish Jellyfin.Plugin.Pgsql/Jellyfin.Plugin.Pgsql.csproj -c Release --no-restore -o /out/plugin && \
    find /out/plugin -type f ! -name "Jellyfin.Plugin.Pgsql*" ! -name "Npgsql*" -delete

# Stage 2: Hardened Jellyfin 12.4 Base Image
FROM jellyfin/jellyfin:12.4

ENV DOTNET_EnableDiagnostics=0 \
    MALLOC_CONF="background_thread:true,dirty_decay_ms:5000,muzzy_decay_ms:0"

ARG APT_REFRESH=0
RUN set -eux; \
    rm -f /etc/apt/sources.list.d/jellyfin*; \
    install -d -m 0755 /etc/apt/keyrings; \
    curl -fsSL https://www.postgresql.org/media/keys/ACCC4CF8.asc -o /etc/apt/keyrings/postgresql.asc; \
    chmod 0644 /etc/apt/keyrings/postgresql.asc; \
    . /etc/os-release; \
    echo "deb [signed-by=/etc/apt/keyrings/postgresql.asc] https://apt.postgresql.org/pub/repos/apt ${VERSION_CODENAME}-pgdg main" > /etc/apt/sources.list.d/pgdg.list; \
    apt-get update; \
    dpkg-query -W -f='${db:Status-Abbrev} ${Package}\n' 'jellyfin*' 2>/dev/null | awk '$1=="ii"{print $2}' | xargs -r apt-mark hold; \
    apt-get upgrade -y --no-install-recommends; \
    apt-get install -y --no-install-recommends postgresql-client-18 tini; \
    command -v fc-cache >/dev/null 2>&1 && fc-cache -f || true; \
    apt-get clean; \
    rm -rf /var/lib/apt/lists/* /tmp/* /var/tmp/*

COPY --from=builder /out/plugin /opt/jellyfin-pgsql
COPY docker/entrypoint.sh /entrypoint.sh
RUN chmod +x /entrypoint.sh

HEALTHCHECK --interval=30s --timeout=30s --start-period=45s --retries=3 \
    CMD curl --noproxy 'localhost' -Lk -fsS "${HEALTHCHECK_URL}" || exit 1

STOPSIGNAL SIGTERM
ENTRYPOINT ["/usr/bin/tini", "--", "/entrypoint.sh"]
