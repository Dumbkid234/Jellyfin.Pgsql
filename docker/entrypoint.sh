#!/bin/bash
set -e

[ -n "$UMASK" ] && umask "$UMASK"

DATA_DIR="${JELLYFIN_DATA_DIR:-/config}"
CONFIG_DIR="${JELLYFIN_CONFIG_DIR:-/config/config}"
PLUGIN_DIR="$DATA_DIR/plugins/PostgreSQL"
BACKUP_DIR="$DATA_DIR/data/PgsqlBackups"

rm -rf "$PLUGIN_DIR"
mkdir -p "$PLUGIN_DIR" "$CONFIG_DIR"
cp -rf /opt/jellyfin-pgsql/* "$PLUGIN_DIR/"

if [ -d "$BACKUP_DIR" ]; then
    ls -1t "$BACKUP_DIR"/*.sql 2>/dev/null | tail -n +3 | xargs -r rm -f
fi

if [ -n "$POSTGRES_HOST" ]; then
    export PGHOST="${POSTGRES_HOST}"
    export PGPORT="${POSTGRES_PORT:-5432}"
    export PGDATABASE="${POSTGRES_DB:-jellyfin}"
    export PGUSER="${POSTGRES_USER:-jellyfin}"
    export PGPASSWORD="${POSTGRES_PASSWORD}"

    PG_TIMEOUT="${POSTGRES_COMMAND_TIMEOUT:-120}"
    CONN_STR="Host=${POSTGRES_HOST};Port=${PGPORT};Database=${PGDATABASE};Username=${PGUSER};Pooling=true;Minimum Pool Size=10;Maximum Pool Size=50;Connection Idle Lifetime=300;Command Timeout=${PG_TIMEOUT};"
    [ -n "$POSTGRES_SSLMODE" ] && CONN_STR="${CONN_STR}SSL Mode=${POSTGRES_SSLMODE};"

    # Images up to 12.4-15 wrote a path here that Jellyfin can't find, so a first start always failed
    if [ -f "$CONFIG_DIR/database.xml" ]; then
        sed -i 's#<PluginAssembly>PostgreSQL/Jellyfin\.Plugin\.Pgsql\.dll<#<PluginAssembly>Jellyfin.Plugin.Pgsql.dll<#' "$CONFIG_DIR/database.xml"
    fi

    for TARGET_XML in "$CONFIG_DIR/database.xml" "$DATA_DIR/database.xml"; do
        if [ ! -f "$TARGET_XML" ]; then
            cat << XML > "$TARGET_XML"
<?xml version="1.0" encoding="utf-8"?>
<DatabaseConfigurationOptions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <DatabaseType>PLUGIN_PROVIDER</DatabaseType>
  <CustomProviderOptions>
    <PluginAssembly>Jellyfin.Plugin.Pgsql.dll</PluginAssembly>
    <PluginName>PostgreSQL</PluginName>
    <ConnectionString>${CONN_STR}</ConnectionString>
  </CustomProviderOptions>
  <LockingBehavior>NoLock</LockingBehavior>
</DatabaseConfigurationOptions>
XML
        fi
    done

    # Wait up to 30s for PostgreSQL (works for both /var/run/postgresql Unix socket and TCP)
    WAIT_MAX="${POSTGRES_WAIT_SECONDS:-30}"
    if command -v pg_isready >/dev/null 2>&1; then
        PG_READY=0
        for i in $(seq 1 "$WAIT_MAX"); do
            if pg_isready -h "$PGHOST" -p "$PGPORT" -U "$PGUSER" -d "$PGDATABASE" -q; then
                echo "[PgSQL] PostgreSQL ready at ${PGHOST}:${PGPORT} (database: ${PGDATABASE})."
                PG_READY=1
                break
            fi
            if [ "$i" -eq 1 ]; then
                echo "[PgSQL] Waiting up to ${WAIT_MAX}s for PostgreSQL at ${PGHOST}:${PGPORT}..."
            fi
            sleep 1
        done
        if [ "$PG_READY" -ne 1 ]; then
            echo "[PgSQL] WARNING: PostgreSQL not ready after ${WAIT_MAX}s; starting Jellyfin anyway."
        fi
    fi
fi

exec /jellyfin/jellyfin "$@"
