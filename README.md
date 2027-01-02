# Jellyfin.Pgsql (Jellyfin 12.4 / .NET 10 / PostgreSQL 18)

A production-hardened fork of [JPVenson/Jellyfin.Pgsql](https://github.com/JPVenson/Jellyfin.Pgsql) built on top of the stock official `jellyfin/jellyfin:12.4` image with `.NET 10` and `Npgsql 10.0.3`, profiled and tested against a 227,000+ item library on PostgreSQL 18.

## Pre-Built Docker Images

* **Rolling 12.4 (recommended):** `ghcr.io/dumbkid234/jellyfin.pgsql:12.4`
* **Pinned releases:** `ghcr.io/dumbkid234/jellyfin.pgsql:12.4-6` (see [Releases](https://github.com/Dumbkid234/Jellyfin.Pgsql/releases) and [CHANGELOG.md](CHANGELOG.md))

~~~bash
docker pull ghcr.io/dumbkid234/jellyfin.pgsql:12.4
~~~

*(GitHub Actions checks Docker Hub daily at `06:00 UTC` and automatically rebuilds `:12.4` only when the upstream `jellyfin/jellyfin:12.4` digest actually changes).*

## What Changed & Why

### Runtime & Plugin Fixes
* **Jellyfin 12.4 & .NET 10 Native:** Compiled against Jellyfin `12.4.0` packages and `Npgsql.EntityFrameworkCore.PostgreSQL 10.0.3` (EF Core 10 broke Npgsql 9.x with `MissingMethodException: ArgumentIsEmpty`). Duplicate `Microsoft.*` and `Jellyfin.*` DLLs are pruned at build time so `AssemblyLoadContext` never collides with the host server.
* **Non-MARS Query Buffering (`BufferingExecutionStrategy`):** *Why:* SQLite allows running an `UPDATE` while iterating an open `SELECT` reader (used by Jellyfin's `MigrateRatingLevels` routine), whereas PostgreSQL throws `NpgsqlOperationInProgressException`. Standard EF Core retry strategies reject Jellyfin's `BeginTransaction()` calls. `BufferingExecutionStrategy` buffers readers in RAM without rejecting user-initiated transactions.
* **Adaptive `SingleQuery` / `SplitQuery` + `ILIKE` Interceptor:** *Why:* Global `SplitQuery` prevented 20+ GB Cartesian OOM spikes on heavy BoxSet/MediaStream scans, **but** caused paged `GET /Items?Limit=500` sweeps (like Maintainerr) to re-run the heavy `BaseItems` deduplication subquery 4–5 times per page. The adaptive interceptor runs bounded `Take(...)` queries with up to 4 lightweight includes (`UserData`, `Images`, `LinkedChildren`, `BaseItemProviders`) as `SingleQuery` (**5x–12x faster** paged sweeps), while forcing `SplitQuery` (and stripping hardcoded `.AsSingleQuery()`) on unpaged queries or heavy includes (`MediaStreams`, `Chapters`, `Trickplay`, `People`, `ItemValues`, `Attachments`). It also rewrites `EF.Functions.Like` to `NpgsqlDbFunctionsExtensions.ILike` so text search is case-insensitive like SQLite and uses GIN trigram indexes.
* **SQLite Compatibility & `STRICT` UUID Aggregates:** *Why:* PostgreSQL sorts `NULL`s opposite to SQLite (breaking `NextUp` / `DatePlayed`), converts `DateTime.MinValue` to `-infinity` (breaking SQL date math and chapter reads), and lacks built-in `min(uuid)`/`max(uuid)` aggregates. This fork enables Npgsql `ReverseNullOrdering`, disables `-infinity` conversions (with a one-time startup migration for legacy `-infinity` rows), preserves `DateTimeKind.Unspecified` as UTC without shifting by local timezone, and installs `STRICT` `min(uuid)`/`max(uuid)` functions (**4x–10x faster** `HashAggregate`).
* **Complete Schema From Empty (12.4-16):** *Why:* The migrations stopped at Jellyfin 10.11.6, so the plugin could not start on an empty database. They now cover everything up to 12.4, skip what a database already has, and the plugin's own triggers and indexes wait until Jellyfin has created the tables.
* **No Text Length Limits (12.4-16):** *Why:* Jellyfin declares maximum lengths that SQLite ignores; PostgreSQL enforced them and rejected the whole row (`22001`), for example a sign-in from an app with a long version string.
* **SQLite Sibling Plugin Bridge (`SQLitePCL.Batteries_V2.Init()`):** *Why:* When Jellyfin runs on PostgreSQL, core never initializes SQLite, causing SQLite-based plugins like **Playback Reporting** to crash with `You need to call SQLitePCL.raw.SetProvider()`. Initializing SQLite once in the provider constructor fixes all SQLite-dependent plugins automatically.

### Self-Healing Database Engine (`EnsurePostgresOptimizations`)
Runs once per boot (lock-free after initial setup):
* **Advisory-Locked `BEFORE INSERT` Deduplication Triggers:** Protects `BaseItemProviders`, `UserData`, and `KeyframeData` against upstream Jellyfin `23505` duplicate-key crashes during on-demand metadata refreshes, concurrent playback progress writes, and Trickplay extraction.
* **12 `CONCURRENTLY` Indexes + Extended Statistics + Bloat Repair:** Automatically drops any `INVALID` non-constraint indexes, verifies table existence via `to_regclass`, creates extended statistics (`stat_baseitems_dedup`), tunes `UserData` autovacuum (`0.02` scale factor), and maintains 12 non-blocking indexes covering `PeopleBaseItemMap`, `AncestorIds`, `MediaSegments`, `Peoples` (`lower("Name")`), and `BaseItems` (`ExtraType`, `OwnerId`, `SeasonId`, `(Type, Name)`, the `PresentationUniqueKey` dedup covering index with `SeriesId`, the `(SortName, Id)` paging index, and the `Id INCLUDE (SortName, Name)` key-lookup index) plus `BaseItemProviders` (`ProviderId || ':' || ProviderValue`, the exact expression Jellyfin filters on for provider-id lookups). The scheduled "Optimize database" task also rebuilds (`REINDEX CONCURRENTLY`) any b-tree index over 8 MB that churn has left below 60% leaf density.
* **Paged Listing Rewrite (`PagedDistinctRewriteInterceptor`):** Rewrites Jellyfin's paged `SELECT DISTINCT` over every `BaseItems` column into "sort the keys, then fetch the page" (identical rows and order), so library pages no longer sort full rows on disk (1.2 s -> ~10 ms with `idx_baseitems_sortname_id`). The split-query siblings of a page (images, user data, linked children, provider ids) embed the same page as a subquery; there the no-op `DISTINCT` is dropped (~700 ms -> ~17 ms each). Grouped ("collapse versions") listings get the same treatment: counts count the groups directly, and pages are picked on the winners' sort keys before full rows are read (`GroupedListingRewrite`). Person search and favourite-people queries keep their visibility checks per person instead of building every visible person-item pair first (`PeopleQueryRewrite`; 0.6-1.3 s -> 35-110 ms for searches of 2+ characters).
* **Unwatched Checks (`DescendantCheckFence`):** Keeps Jellyfin's "does this folder hold an unwatched (or in-progress) item?" tests as per-folder checks instead of one over the whole library (300 ms -> 20 ms, identical results).
* **Grouped Winners Up Front (`GroupedWinnersCte`):** Computes a filtered, grouped listing's items once before choosing the page, where the planner could otherwise walk the whole library (5,400 ms -> 190 ms, identical results).
* **Filter Lists Up Front (`FilterListsCte`):** Computes each blocked-tag and watched list once per statement and checks folders against it before opening items (in-progress series 1,300 ms -> 60-110 ms, episode counts 246 ms -> 43 ms, identical results).
* **Concurrent Save Safety (`ItemValueReuseInterceptor`, `OrphanItemValueCleanup`):** *Why:* Jellyfin's save code assumes SQLite's single writer. On PostgreSQL two saves adding the same new genre, tag, studio or artist failed (`23505` / `23503`) or deadlocked (`40P01`), losing the whole item update, and the unused-value cleanup could silently drop a link another save was adding. New values are now inserted in one fixed order with `ON CONFLICT DO NOTHING` and shared between saves (1,920-save stress test: 717 failures -> 0, under 1 ms extra per save), and the cleanup Jellyfin ran on every item deletion (12% of all database time) is batched into one safe run up to a minute later.

### Container & Backup Hardening
* **`tini` PID 1 Zombie Reaper:** *Why:* Running Jellyfin directly as PID 1 can leave orphaned `ffmpeg` / `ffprobe` / `pg_dump` processes as `<defunct>` zombies after abrupt kills. `tini` reaps orphaned child processes automatically and forwards `SIGTERM` cleanly so `NpgsqlConnection.ClearAllPools()` runs on stop.
* **`jemalloc` Background Memory Return (`MALLOC_CONF`):** *Why:* Official Jellyfin preloads `libjemalloc.so.2` (which ignores glibc's `MALLOC_TRIM_THRESHOLD_`). Setting `background_thread:true,dirty_decay_ms:5000,muzzy_decay_ms:5000` returns freed native RAM from large scans and image decoding back to the OS within 5 seconds when idle.
* **PostgreSQL Readiness Gate (`pg_isready`) + 45s Healthcheck Start Period:** *Why:* On hosts like Unraid where `/tmp/pg-socket` lives in volatile RAM, Jellyfin can boot before PostgreSQL finishes creating `.s.PGSQL.5432`. `entrypoint.sh` waits up to `POSTGRES_WAIT_SECONDS` (default `30s`) for Postgres (Unix socket or TCP) before starting Jellyfin, and `HEALTHCHECK --start-period=45s` prevents false unhealthy alerts during boot waits.
* **Leaner, Security-Patched Base Image:** Removes Jellyfin's `master` dev APT source before running `apt-get upgrade` (so only official Debian `trixie`/`security` patches apply and `jellyfin-ffmpeg` is held), drops `gnupg`/`lsb-release` in favor of Debian's native `.asc` keyring and `/etc/os-release`, installs `postgresql-client-18`, pre-warms the CJK/anime `fontconfig` cache (`fc-cache -f`), and sets `DOTNET_EnableDiagnostics=0`.
* **Safe, Portable Backups:** Drains `pg_dump`/`psql` pipes concurrently to avoid 64 KB pipe deadlocks, passes `--no-owner --no-privileges` so non-superuser roles can restore, restores atomically inside a single transaction, never writes `POSTGRES_PASSWORD` to `database.xml`, disables Npgsql Kerberos/GSS probes, and rotates old `.sql` backups automatically.

## Docker Compose Example

~~~yaml
services:
  postgres:
    image: postgres:18
    shm_size: 4g # Important: Docker's 64MB default breaks Postgres parallel queries on large libraries
    environment:
      - POSTGRES_DB=jellyfin
      - POSTGRES_USER=jellyfin
      - POSTGRES_PASSWORD=changeme
    volumes:
      - ./postgres-data:/var/lib/postgresql
      - /tmp/pg-socket:/var/run/postgresql # Optional: Unix domain socket for lowest latency
    restart: unless-stopped

  jellyfin:
    image: ghcr.io/dumbkid234/jellyfin.pgsql:12.4
    environment:
      - POSTGRES_HOST=/var/run/postgresql # Use "postgres" for TCP, or "/var/run/postgresql" for Unix socket
      - POSTGRES_PORT=5432
      - POSTGRES_DB=jellyfin
      - POSTGRES_USER=jellyfin
      - POSTGRES_PASSWORD=changeme
      # Optional overrides:
      # - POSTGRES_COMMAND_TIMEOUT=120
      # - POSTGRES_SSLMODE=Prefer
      # - POSTGRES_JIT=off
      # - POSTGRES_SYNCHRONOUS_COMMIT=off
      # - POSTGRES_WAIT_SECONDS=30
      # - UMASK=022
    volumes:
      - ./config:/config
      - ./cache:/cache
      - ./media:/media
      - /tmp/pg-socket:/var/run/postgresql # Optional: Unix domain socket
    ports:
      - 8096:8096
    restart: unless-stopped
~~~

## New Server or Move From SQLite

**New server:** create an empty database (UTF-8) and start the container with the `POSTGRES_*` variables below. The first start creates all tables; then open Jellyfin and follow its setup wizard.

**Move an existing SQLite server** (it must already run Jellyfin 12.4; keep a copy of the whole config folder):

1. Create an empty database, start this image once with an **empty** config folder so it creates the tables, and stop it again.
2. Stop the old Jellyfin and copy its data with [pgloader](https://pgloader.io) and [`docker/jellyfindb.load`](docker/jellyfindb.load):

   ~~~bash
   docker run --rm --network your-network \
     -e POSTGRES_HOST=postgres -e POSTGRES_PORT=5432 -e POSTGRES_DB=jellyfin \
     -e POSTGRES_USER=jellyfin -e POSTGRES_PASSWORD=your_password \
     -v /path/to/old/config:/config \
     -v /path/to/jellyfindb.load:/jellyfindb.load:ro \
     dimitri/pgloader:latest pgloader /jellyfindb.load
   ~~~

   The `errors` column must be 0 for every table.
3. Start this image with the old config folder. Remove `config/database.xml` from it first, so the container writes one for PostgreSQL.

## Environment Variables

| Variable | Default | Description |
| :--- | :--- | :--- |
| `POSTGRES_HOST` | `jellyfin` | PostgreSQL hostname, IP, or Unix socket directory (e.g. `/var/run/postgresql`) |
| `POSTGRES_PORT` | `5432` | PostgreSQL port |
| `POSTGRES_DB` | `jellyfin` | Database name |
| `POSTGRES_USER` | `jellyfin` | PostgreSQL role/username |
| `POSTGRES_PASSWORD` | *(required)* | Database password (read from env at runtime; never written to `database.xml`) |
| `POSTGRES_SSLMODE` | `Prefer` | `Disable`, `Allow`, `Prefer`, `Require`, `VerifyCA`, `VerifyFull` |
| `POSTGRES_COMMAND_TIMEOUT` | `120` | Query timeout in seconds (`0` = unlimited) |
| `POSTGRES_JIT` | `off` | Set to `on` to re-enable PostgreSQL JIT (disabled by default to avoid query stalls) |
| `POSTGRES_SYNCHRONOUS_COMMIT` | `off` | Set to `on` for strict per-transaction synchronous WAL flushes |
| `POSTGRES_WAIT_SECONDS` | `30` | Max seconds `entrypoint.sh` waits via `pg_isready` for Postgres at startup |
| `UMASK` | *(system)* | Optional file creation mask (e.g. `022`) |
