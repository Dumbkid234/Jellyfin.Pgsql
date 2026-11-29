# Changelog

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
