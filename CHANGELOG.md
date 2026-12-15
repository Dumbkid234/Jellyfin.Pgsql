# Changelog

## 12.4-10
* **Post-Scan Statistics (`RefreshStatistics`):** Jellyfin 12.4 calls the provider's `RefreshStatistics` after every library scan, which this provider did not implement (a no-op). It now runs a plain `ANALYZE` (statistics only, no `VACUUM`) so newly added items are planned on current statistics immediately instead of at the next 6-hourly "Optimize database" run. Lock-safe: skipped while Stage B (`CONCURRENTLY` index builds) or the scheduled `VACUUM ANALYZE` runs (same `SHARE UPDATE EXCLUSIVE` lock; both refresh statistics themselves), and bounded by `lock_timeout = 5s` (`55P03` is logged and skipped, never retried in a loop). (Adapted from upstream `6ca247f`, queued in the 12.5 checklist.)
* **EF Core Design-Time Alignment:** `Microsoft.EntityFrameworkCore.Design` and the pinned `dotnet-ef` tool bumped `10.0.3` -> `10.0.14` to match the EF Core runtime Jellyfin 12.4 ships (design-time only; pruned from the image, no runtime change). `Npgsql.EntityFrameworkCore.PostgreSQL` stays `10.0.3`.

## 12.4-9
* **Paged Library Listing Rewrite (`PagedDistinctRewriteInterceptor`):** Jellyfin pages item lists as `SELECT DISTINCT` over every `BaseItems` column (a no-op: every row carries the primary key) sorted by `SortName`/`Id` with `LIMIT`/`OFFSET`, which made PostgreSQL hash and sort every matching ~1.5 KB row per page (~1.2 s and ~60 MB of temp files per page; ~480 GB of temp writes in 4 days on a 228k-item library). A `DbCommandInterceptor` now rewrites exactly that SQL shape into "sort the keys, then fetch the page" (identical rows and order; verified with `EXPLAIN ANALYZE` and a row-for-row comparison on the live database). Any other SQL passes through untouched.
* **New `idx_baseitems_sortname_id`:** `("SortName" NULLS FIRST, "Id" NULLS FIRST) INCLUDE ("Type", "IsVirtualItem", "MediaType", "IsFolder")` turns the key sort into an index-only ordered scan: 1,194 ms -> 9.7 ms at `OFFSET 40000`, 0.9 ms on page 1 (26 MB). Created `CONCURRENTLY` by Stage B like the other managed indexes.

## 12.4-8
* **Scheduled DB Optimization Self-Repair:** Cached the PostgreSQL connection string in `PgSqlDatabaseProvider` and wired `RunScheduledOptimisation` ("Optimize database") to reset optimization states/cooldowns, run Stage A, and **await** Stage B (`EnsurePostgresIndexesAsync`, cancellation-aware) *before* `VACUUM ANALYZE`—eliminating `SHARE UPDATE EXCLUSIVE` lock contention while ensuring transient boot failures, fresh DBs, or table-recreating migrations self-heal without a restart.
* **Convention-Level UTC DateTime Conversion:** Added `UtcDateTimeConverter` in `ConfigureConventions` (`Properties<DateTime>()`, which covers both `DateTime` and `DateTime?`) so `DateTime` properties added by Jellyfin's `ApplyConfigurationsFromAssembly` after `OnModelCreating` are always UTC-converted.
* **CI & Entrypoint Cleanup:** Deleted 5 leftover upstream files (`.github/renovate.json`, `changelog.yaml`, `command-dispatch.yaml`, `command-rebase.yaml`, `sync-labels.yaml`), hardened the `docker-build.yml` DLL-pruning smoke check (`if ls ...; then exit 1; fi` instead of `! ls` under `set -e`), and added a timeout warning to `docker/entrypoint.sh` if `pg_isready` times out.

## 12.4-7
* **Hardened GitHub Actions CI & Smoke Testing:** Isolated tag-push concurrency groups (`docker-publish-<tag>` vs `rolling`) so queued releases can never be silently cancelled; upgraded all workflow actions to Node 24 majors (`checkout@v7`, `setup-buildx-action@v4`, `login-action@v4`, `build-push-action@v7`, `action-gh-release@v3`); added `paths-ignore` for Markdown/LICENSE edits; added a pre-push container smoke test (`pg_dump`/`psql` 18.x, `tini`, `bash -n /entrypoint.sh`, plugin DLL pruning check); and synchronized weekly `APT_REFRESH` build-args across smoke and push builds (plus `ignore-error=true` on GHA cache export).
* **Off-Thread Optimization Guard with Backoff:** Split `EnsurePostgresOptimizations` into fast core DDL + off-thread background `CONCURRENTLY` index verification, added 3-state tracking with a 30-minute retry cooldown on transient errors, skipped retries on `42501` insufficient-privilege errors, explicitly schema-qualified `public.` trigger functions/tables, and bumped `RunScheduledOptimisation` (`VACUUM ANALYZE`) timeout to 30 minutes.
* **Hardened Backup & Restore:** Replaced shell-quoted `Arguments` with `ProcessStartInfo.ArgumentList`, added cancellation-safe process termination (`Kill(entireProcessTree: true)` without masking `OperationCanceledException` behind pipe-close `IOException`), wrote `pg_dump` backups atomically via `.sql.tmp`, added a non-pooled pre-flight extension/superuser check before `DROP SCHEMA public CASCADE`, preserved the standard `public` schema comment, and added post-restore `ANALYZE`.
* **Hardened Query Interceptor & Reflection:** Restricted `ForceSplitQueryInterceptor` to walk only the outer `Arguments[0]` operator chain so nested subquery `Take` calls never trigger `AsSingleQuery`; explicitly bound `ReverseNullOrdering(bool)` via Reflection with a one-time warning if missing.
* **Container & Tooling Cleanup:** Set jemalloc `muzzy_decay_ms:0` to match jemalloc 5.3 immediate purge defaults and updated `.config/dotnet-tools.json` `dotnet-ef` from `9.0.11` to `10.0.3`.

## 12.4-6
* **Added `tini` as PID 1** (`ENTRYPOINT ["/usr/bin/tini", "--", "/entrypoint.sh"]`) to automatically reap orphaned `ffmpeg`/`ffprobe`/`pg_dump` zombie processes while cleanly forwarding `SIGTERM`.
* **Tuned `jemalloc` (`MALLOC_CONF="background_thread:true,dirty_decay_ms:5000,muzzy_decay_ms:5000"`)** so native RAM freed after large scans and image decoding returns to the host OS within 5 seconds when idle.
* **Hardened APT & base image:** Removed Jellyfin's `master` dev APT repo before `apt-get upgrade` so only official Debian security patches apply (while holding installed `jellyfin*` packages), dropped `gnupg`/`lsb-release` in favor of Debian's native `.asc` keyring and `/etc/os-release`, added `.dockerignore` + split `.csproj` restore caching, pre-warmed CJK/anime `fontconfig` cache (`fc-cache -f`), raised `HEALTHCHECK --start-period` to `45s`, and added `DOTNET_EnableDiagnostics=0`.
* **Added `pg_isready` startup gate (`POSTGRES_WAIT_SECONDS=30`)** in `docker/entrypoint.sh` so container startups wait cleanly for PostgreSQL (Unix socket or TCP) after host reboots.
* **Smart CI Scheduling:** GitHub Actions checks Docker Hub's `jellyfin/jellyfin:12.4` digest daily at `06:00 UTC` and skips rebuilding unless the upstream base image changed.

## 12.4-4
* **Raised adaptive `SingleQuery` lightweight include cap from `<= 3` to `<= 4`** so queries including `BaseItemProviders`, `UserData`, `BaseItemImageInfos`, and `LinkedChildren` execute in 1 query instead of 5 (~70% faster for Maintainerr cleanup rules).
* **Upgraded `idx_baseitems_dedup_cover` to `idx_baseitems_dedup_cover_v2`** adding `"SeriesId"` to `INCLUDE` so tag-restricted user queries also run as 100% Index-Only Scans.

## 12.4-3
* **Added adaptive `SingleQuery` / `SplitQuery` logic** in `ForceSplitQueryInterceptor` to avoid repeating the `BaseItems` deduplication subquery 4x per page on bounded paged requests while keeping `SplitQuery` on unpaged and heavy-include queries.
* **Enforced `STRICT` on `min_uuid_state` / `max_uuid_state`**, cutting `HashAggregate` CPU time by 4x–10x on existing databases upgraded from 12.1.
* **Added `idx_baseitems_dedup_cover` and `stat_baseitems_dedup`** extended statistics on `BaseItems`.

## 12.4-2
* **Added 3 profiled `CONCURRENTLY` indexes** with `to_regclass` guards: `idx_mediasegments_item_type` (eliminated 41.5M+ sequential scans on `MediaSegments`), `idx_peoples_lower_name_type`, and `idx_baseitems_seasonid`.
* **Preserved Unix domain socket `Host` paths (`/var/run/postgresql`)** and default `NoResetOnClose=false`.

## 12.4-1
* **Initial Jellyfin `12.4.0` / `.NET 10` / `Npgsql 10.0.3` release** with `postgresql-client-18`, build-time DLL deduplication, `BufferingExecutionStrategy`, `ForceSplitQueryInterceptor` (`AsSingleQuery` unwrap + `ILike` rewrite), `ReverseNullOrdering`, `DisableDateTimeInfinityConversions` + one-time legacy `-infinity` cleanup, `SQLitePCL.Batteries_V2.Init()` Playback Reporting bridge, advisory-locked triggers (`BaseItemProviders`, `UserData`, `KeyframeData`), UUID `min`/`max` aggregates, pipe-deadlock-free `pg_dump`/`psql` with `--no-owner --no-privileges`, atomic schema restore, and GHCR release automation.
