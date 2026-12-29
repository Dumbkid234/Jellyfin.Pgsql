using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.DbConfiguration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Configures Jellyfin to use a PostgreSQL database.
/// </summary>
[JellyfinDatabaseProviderKey("Jellyfin-PgSql")]
public sealed class PgSqlDatabaseProvider : IJellyfinDatabaseProvider
{
    private const string BackupFolderName = "PgsqlBackups";
    private static readonly string LatestMigrationId = typeof(PgSqlDatabaseProvider).Assembly.GetTypes()
        .Select(t => t.GetCustomAttribute<MigrationAttribute>()?.Id)
        .Where(id => id is not null)
        .Max(StringComparer.Ordinal)!;

    private static int _coreOptState;
    private static long _nextCoreAttemptTicks;
    private static int _indexOptState;
    private static long _nextIndexAttemptTicks;
    private static int _reverseNullLogged;
    private static string? _optConnString;
    private static int _scheduledOptRunning;
    private readonly ILogger<PgSqlDatabaseProvider> _logger;
    private readonly IApplicationPaths _applicationPaths;
    private DatabaseConfigurationOptions? _databaseConfiguration;

    /// <summary>
    /// Initializes a new instance of the <see cref="PgSqlDatabaseProvider"/> class.
    /// </summary>
    /// <param name="applicationPaths">Service to construct the backup paths.</param>
    /// <param name="logger">A logger.</param>
    public PgSqlDatabaseProvider(IApplicationPaths applicationPaths, ILogger<PgSqlDatabaseProvider> logger)
    {
        AppContext.SetSwitch("Npgsql.DisableDateTimeInfinityConversions", true);

        try
        {
            SQLitePCL.Batteries_V2.Init();
        }
        catch
        {
            // Ignore if already initialized by host.
        }

        _applicationPaths = applicationPaths;
        _logger = logger;
    }

    /// <inheritdoc/>
    public IDbContextFactory<JellyfinDbContext>? DbContextFactory { get; set; }

    /// <inheritdoc/>
    public void Initialise(DbContextOptionsBuilder options, DatabaseConfigurationOptions databaseConfiguration)
    {
        _databaseConfiguration = databaseConfiguration;
        var customOptions = databaseConfiguration.CustomProviderOptions?.Options;

        var connectionBuilder = GetConnectionBuilder(databaseConfiguration);
        connectionBuilder.ApplicationName = $"jellyfin+{FileVersionInfo.GetVersionInfo(Assembly.GetEntryAssembly()!.Location).FileVersion}";

        var safeConn = new NpgsqlConnectionStringBuilder(connectionBuilder.ToString()) { Password = null }.ToString();
        _logger.LogInformation("PostgreSQL connection string: {ConnectionString}", safeConn);

        _optConnString = connectionBuilder.ToString();
        OrphanItemValueCleanup.Instance.Configure(_optConnString, _logger);
        if (IsSchemaCurrent(_optConnString))
        {
            EnsurePostgresOptimizations(_optConnString, runIndexesInBackground: true);
        }
        else
        {
            // Empty or older database: Jellyfin creates or updates the tables right after this. Doing it now would add
            // indexes the migrations are about to create themselves, or find no tables at all.
            _ = OptimizeAfterMigrationsAsync(_optConnString);
        }

        options
            .UseNpgsql(connectionBuilder.ToString(), pgSqlOptions =>
            {
                pgSqlOptions.MigrationsAssembly(GetType().Assembly.FullName);
                pgSqlOptions.ExecutionStrategy(dependencies => new BufferingExecutionStrategy(dependencies));
                pgSqlOptions.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                var reverseNullMethod = pgSqlOptions.GetType().GetMethod(
                    "ReverseNullOrdering",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                    binder: null,
                    types: new[] { typeof(bool) },
                    modifiers: null);
                if (reverseNullMethod is null)
                {
                    if (Interlocked.Exchange(ref _reverseNullLogged, 1) == 0)
                    {
                        _logger.LogWarning("[PgSQL] Npgsql ReverseNullOrdering(bool) not found; NULL sort order will differ from SQLite.");
                    }
                }
                else
                {
                    reverseNullMethod.Invoke(pgSqlOptions, new object[] { true });
                }

                pgSqlOptions.CommandTimeout(connectionBuilder.CommandTimeout);
            })
            .AddInterceptors(ForceSplitQueryInterceptor.Instance, PagedDistinctRewriteInterceptor.Instance, ItemValueReuseInterceptor.Instance, OrphanItemValueCleanup.Instance)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.MultipleCollectionIncludeWarning));

        var enableSensitiveDataLogging = GetCustomDatabaseOption(customOptions, "EnableSensitiveDataLogging", e => e.Equals(bool.TrueString, StringComparison.OrdinalIgnoreCase), () => false);
        if (enableSensitiveDataLogging)
        {
            options.EnableSensitiveDataLogging(true);
            _logger.LogInformation("EnableSensitiveDataLogging is enabled on PostgreSQL connection");
        }
    }

    /// <inheritdoc/>
    public async Task RunScheduledOptimisation(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _scheduledOptRunning, 1);
        try
        {
            await RunScheduledOptimisationCore(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _scheduledOptRunning, 0);
        }
    }

    /// <inheritdoc/>
    public async Task RefreshStatistics(CancellationToken cancellationToken)
    {
        // Jellyfin calls this after every library scan. Plain ANALYZE (no VACUUM) so new items are planned on current
        // statistics right away instead of at the next 6-hourly "Optimize database" run. Stage B's CONCURRENTLY index
        // builds and the scheduled VACUUM ANALYZE hold the same SHARE UPDATE EXCLUSIVE lock and refresh statistics
        // themselves, so skip while either runs; lock_timeout keeps it from queueing behind anything else.
        if (DbContextFactory is null || Volatile.Read(ref _indexOptState) == 1 || Volatile.Read(ref _scheduledOptRunning) == 1)
        {
            return;
        }

        try
        {
            var context = await DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (context.ConfigureAwait(false))
            {
                if (!context.Database.IsNpgsql()
                    || !await context.BaseItems.AnyAsync(e => !e.IsFolder && e.Type != "PLACEHOLDER", cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                context.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
                await context.Database.ExecuteSqlRawAsync("SET lock_timeout = '5s'; ANALYZE; RESET lock_timeout;", cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("[PgSQL] Refreshed planner statistics after library scan (ANALYZE)");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "55P03")
        {
            _logger.LogInformation("[PgSQL] Skipped post-scan ANALYZE: a table was busy (lock_timeout); autovacuum and the scheduled optimisation will cover it");
        }
    }

    private async Task RunScheduledOptimisationCore(CancellationToken cancellationToken)
    {
        var optConnString = Volatile.Read(ref _optConnString);
        if (optConnString is not null)
        {
            Interlocked.CompareExchange(ref _coreOptState, 0, 2);
            Interlocked.CompareExchange(ref _indexOptState, 0, 2);
            Interlocked.Exchange(ref _nextCoreAttemptTicks, 0);
            Interlocked.Exchange(ref _nextIndexAttemptTicks, 0);
            if (EnsurePostgresOptimizations(optConnString, runIndexesInBackground: false))
            {
                await EnsurePostgresIndexesAsync(optConnString, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await OrphanItemValueCleanup.RunAsync(optConnString, cancellationToken).ConfigureAwait(false);
            }
            catch (NpgsqlException ex)
            {
                _logger.LogWarning(ex, "[PgSQL] Unused item value cleanup failed; will retry at the next optimisation");
            }

            await RebuildBloatedIndexesAsync(optConnString, cancellationToken).ConfigureAwait(false);
        }

        if (DbContextFactory is null)
        {
            return;
        }

        var context = await DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            if (context.Database.IsNpgsql())
            {
                var hasItems = await context.BaseItems.AnyAsync(e => !e.IsFolder && e.Type != "PLACEHOLDER", cancellationToken).ConfigureAwait(false);
                context.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
                await context.Database.ExecuteSqlRawAsync(hasItems ? "VACUUM ANALYZE" : "VACUUM", cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("PostgreSQL database optimized successfully");
            }
        }
    }

    /// <summary>
    /// Rebuilds b-tree indexes that churn has left half empty. UserData (playback progress written every few seconds) and
    /// ItemValuesMap (rewritten on every metadata refresh) leave their indexes at 42-50% leaf density within days, so every
    /// lookup reads about twice the pages it needs (UserData's four indexes: 63 MB -> 31 MB rebuilt; PK_ItemValuesMap
    /// 118 MB -> 65 MB, which halved Jellyfin's every-few-seconds orphan-ItemValues DELETE from 42 ms to 24 ms).
    /// Uses pgstattuple's pgstatindex (created if missing and allowed; skipped otherwise), only touches public b-tree
    /// indexes over 8 MB below 60% density, rebuilds them one at a time with REINDEX CONCURRENTLY (no write locks), and
    /// drops the leftover *_ccnew index if a rebuild fails. Runs from the scheduled "Optimize database" task.
    /// </summary>
    private async Task RebuildBloatedIndexesAsync(string connectionString, CancellationToken cancellationToken)
    {
        try
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using (var ext = conn.CreateCommand())
            {
                ext.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pgstattuple')";
                if (!(bool)(await ext.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false))
                {
                    try
                    {
                        ext.CommandText = "CREATE EXTENSION IF NOT EXISTS pgstattuple";
                        await ext.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (PostgresException ex)
                    {
                        _logger.LogDebug("[PgSQL] Index bloat check skipped: pgstattuple unavailable ({State})", ex.SqlState);
                        return;
                    }
                }
            }

            var bloated = new List<(string Name, long Bytes, double Density)>();
            await using (var q = conn.CreateCommand())
            {
                q.CommandTimeout = 300;
                q.CommandText = @"
                    SELECT i.relname, pg_relation_size(i.oid), (pgstatindex(i.oid)).avg_leaf_density
                    FROM pg_index x
                    JOIN pg_class i ON i.oid = x.indexrelid
                    JOIN pg_am a ON a.oid = i.relam
                    WHERE a.amname = 'btree' AND x.indisvalid AND x.indisready
                      AND i.relnamespace = 'public'::regnamespace
                      AND pg_relation_size(i.oid) > 8 * 1024 * 1024
                      AND i.relname NOT LIKE '%\_ccnew%'";
                await using var rd = await q.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await rd.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var density = rd.IsDBNull(2) ? 100d : rd.GetDouble(2);
                    if (density < 60d)
                    {
                        bloated.Add((rd.GetString(0), rd.GetInt64(1), density));
                    }
                }
            }

            foreach (var (name, bytes, density) in bloated)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandTimeout = 1800;
                    cmd.CommandText = $"REINDEX INDEX CONCURRENTLY public.\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation("[PgSQL] Rebuilt bloated index {Index} ({Size} MB at {Density:F0}% leaf density)", name, bytes / 1048576, density);
                }
                catch (PostgresException ex)
                {
                    _logger.LogWarning("[PgSQL] Could not rebuild index {Index} ({State}: {Message}); will retry at the next optimisation", name, ex.SqlState, ex.MessageText);
                    try
                    {
                        await using var drop = conn.CreateCommand();
                        drop.CommandText = $"DROP INDEX CONCURRENTLY IF EXISTS public.\"{(name + "_ccnew").Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
                        await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (PostgresException)
                    {
                        // Stage A drops any INVALID index at the next start
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NpgsqlException ex)
        {
            _logger.LogWarning(ex, "[PgSQL] Index bloat check failed; will retry at the next optimisation");
        }
    }

    /// <inheritdoc/>
    public void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.UseCollation("C");

        var utcConverter = new ValueConverter<DateTime, DateTime>(
            v => v.Kind == DateTimeKind.Utc ? v : (v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc)),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                {
                    property.SetValueConverter(utcConverter);
                }
            }
        }
    }

    /// <inheritdoc/>
    public Task RunShutdownTask(CancellationToken cancellationToken)
    {
        NpgsqlConnection.ClearAllPools();
        _logger.LogInformation("PostgreSQL connection pools cleared on shutdown");
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();

        // Jellyfin's entities declare maximum lengths that SQLite ignores, so longer values do reach the database (a 48
        // character app version from a Seerr development build). PostgreSQL would reject the whole row (22001).
        configurationBuilder.Conventions.Remove<MaxLengthAttributeConvention>();
        configurationBuilder.Conventions.Remove<StringLengthAttributeConvention>();
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        IEnumerable<string> args,
        IDictionary<string, string?> env,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var (key, val) in env)
        {
            psi.Environment[key] = val;
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        using var registration = cancellationToken.Register(static state =>
        {
            var proc = (Process)state!;
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process already exited.
            }
        }, process);

        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(stdOutTask, stdErrTask, process.WaitForExitAsync()).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return (process.ExitCode, await stdOutTask.ConfigureAwait(false), await stdErrTask.ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public async Task<string> MigrationBackupFast(CancellationToken cancellationToken)
    {
        var key = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var backupFolder = Path.Combine(_applicationPaths.DataPath, BackupFolderName);
        Directory.CreateDirectory(backupFolder);

        var connectionBuilder = GetConnectionBuilder(_databaseConfiguration);
        var backupFile = Path.Combine(backupFolder, $"{key}_{connectionBuilder.Database}.sql");
        var tmpFile = backupFile + ".tmp";

        var args = new[]
        {
            $"--host={connectionBuilder.Host}",
            $"--port={connectionBuilder.Port}",
            $"--username={connectionBuilder.Username}",
            $"--dbname={connectionBuilder.Database}",
            $"--file={tmpFile}",
            "--no-password",
            "--clean",
            "--if-exists",
            "--no-owner",
            "--no-privileges"
        };
        var env = new Dictionary<string, string?>
        {
            ["PGPASSWORD"] = connectionBuilder.Password ?? string.Empty,
            ["PGSSLMODE"] = ToLibpqSslMode(connectionBuilder.SslMode)
        };

        _logger.LogInformation("Starting PostgreSQL backup: {BackupFile}", backupFile);
        try
        {
            var (exitCode, _, error) = await RunProcessAsync("pg_dump", args, env, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                _logger.LogError("pg_dump failed with exit code {ExitCode}: {Error}", exitCode, error);
                throw new InvalidOperationException($"pg_dump failed: {error}");
            }

            File.Move(tmpFile, backupFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpFile))
            {
                try
                {
                    File.Delete(tmpFile);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }

        _logger.LogInformation("PostgreSQL backup completed successfully: {BackupFile}", backupFile);
        return key;
    }

    /// <inheritdoc/>
    public async Task RestoreBackupFast(string key, CancellationToken cancellationToken)
    {
        var connectionBuilder = GetConnectionBuilder(_databaseConfiguration);
        var backupFile = Path.Combine(_applicationPaths.DataPath, BackupFolderName, $"{key}_{connectionBuilder.Database}.sql");

        if (!File.Exists(backupFile))
        {
            _logger.LogCritical("Tried to restore a backup that does not exist: {Key}", key);
            return;
        }

        var preFlightConnStr = new NpgsqlConnectionStringBuilder(connectionBuilder.ToString()) { Pooling = false }.ToString();
        await using (var preFlightConn = new NpgsqlConnection(preFlightConnStr))
        {
            await preFlightConn.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var extCmd = preFlightConn.CreateCommand();
            extCmd.CommandText = @"
                SELECT e.extname, (SELECT rolsuper FROM pg_roles WHERE rolname = current_user) AS am_superuser
                FROM pg_extension e
                JOIN pg_namespace n ON n.oid = e.extnamespace
                WHERE n.nspname = 'public' AND e.extname <> 'pg_trgm';";
            await using var reader = await extCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var blocking = new List<string>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var isSuperuser = !reader.IsDBNull(1) && reader.GetBoolean(1);
                if (!isSuperuser)
                {
                    blocking.Add(reader.GetString(0));
                }
            }

            if (blocking.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Cannot restore backup safely: non-trusted extension(s) [{string.Join(", ", blocking)}] exist in schema public and role '{connectionBuilder.Username}' is not a superuser.");
            }
        }

        NpgsqlConnection.ClearAllPools();

        var env = new Dictionary<string, string?>
        {
            ["PGPASSWORD"] = connectionBuilder.Password ?? string.Empty,
            ["PGSSLMODE"] = ToLibpqSslMode(connectionBuilder.SslMode)
        };
        var restoreArgs = new[]
        {
            $"--host={connectionBuilder.Host}",
            $"--port={connectionBuilder.Port}",
            $"--username={connectionBuilder.Username}",
            $"--dbname={connectionBuilder.Database}",
            "--no-password",
            "--quiet",
            "--set=ON_ERROR_STOP=1",
            "--single-transaction",
            "--command=DROP SCHEMA public CASCADE; CREATE SCHEMA public AUTHORIZATION pg_database_owner; GRANT USAGE ON SCHEMA public TO PUBLIC; COMMENT ON SCHEMA public IS 'standard public schema';",
            $"--file={backupFile}"
        };

        _logger.LogInformation("Starting PostgreSQL restore from: {BackupFile}", backupFile);
        var (exitCode, _, error) = await RunProcessAsync("psql", restoreArgs, env, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            _logger.LogError("psql restore failed with exit code {ExitCode}: {Error}", exitCode, error);
            throw new InvalidOperationException($"psql restore failed: {error}");
        }

        var analyzeArgs = new[]
        {
            $"--host={connectionBuilder.Host}",
            $"--port={connectionBuilder.Port}",
            $"--username={connectionBuilder.Username}",
            $"--dbname={connectionBuilder.Database}",
            "--no-password",
            "--quiet",
            "--command=ANALYZE;"
        };
        var (analyzeExit, _, analyzeErr) = await RunProcessAsync("psql", analyzeArgs, env, cancellationToken).ConfigureAwait(false);
        if (analyzeExit != 0)
        {
            _logger.LogWarning("Post-restore ANALYZE failed with exit code {ExitCode}: {Error}", analyzeExit, analyzeErr);
        }

        _logger.LogInformation("PostgreSQL restore completed successfully from: {BackupFile}", backupFile);
    }

    /// <inheritdoc/>
    public Task DeleteBackup(string key)
    {
        var connectionBuilder = GetConnectionBuilder(_databaseConfiguration);
        var backupFolder = Path.Combine(_applicationPaths.DataPath, BackupFolderName);
        var backupFile = Path.Combine(backupFolder, $"{key}_{connectionBuilder.Database}.sql");

        if (!File.Exists(backupFile))
        {
            _logger.LogCritical("Tried to delete a backup that does not exist: {Key}", key);
            return Task.CompletedTask;
        }

        foreach (var olderBackup in Directory.EnumerateFiles(backupFolder, $"*_{connectionBuilder.Database}.sql"))
        {
            if (!string.Equals(olderBackup, backupFile, StringComparison.Ordinal))
            {
                File.Delete(olderBackup);
                _logger.LogInformation("Deleted older backup file: {BackupFile}", olderBackup);
            }
        }

        _logger.LogInformation("Keeping latest pre-migration backup: {BackupFile}", backupFile);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task PurgeDatabase(JellyfinDbContext dbContext, IEnumerable<string>? tableNames)
    {
        ArgumentNullException.ThrowIfNull(tableNames);
        var truncateAllQuery = string.Join('\n', tableNames.Select(t => $"TRUNCATE TABLE \"{t}\" RESTART IDENTITY CASCADE;"));
        await dbContext.Database.ExecuteSqlRawAsync(truncateAllQuery).ConfigureAwait(false);
        _logger.LogInformation("PostgreSQL database tables purged successfully");
    }

    private static string ToLibpqSslMode(SslMode sslMode) => sslMode switch
    {
        SslMode.Disable => "disable",
        SslMode.Allow => "allow",
        SslMode.Require => "require",
        SslMode.VerifyCA => "verify-ca",
        SslMode.VerifyFull => "verify-full",
        _ => "prefer"
    };

    private static T? GetCustomDatabaseOption<T>(ICollection<CustomDatabaseOption>? options, string key, Func<string, T> converter, Func<T>? defaultValue = null)
    {
        var value = options?.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        return value is not null ? converter(value.Value) : (defaultValue is not null ? defaultValue() : default);
    }

    private static NpgsqlConnectionStringBuilder GetConnectionBuilder(DatabaseConfigurationOptions? databaseConfiguration)
    {
        var options = databaseConfiguration?.CustomProviderOptions?.Options;
        var rawConnStr = databaseConfiguration?.CustomProviderOptions?.ConnectionString;
        var cb = string.IsNullOrWhiteSpace(rawConnStr) ? new NpgsqlConnectionStringBuilder() : new NpgsqlConnectionStringBuilder(rawConnStr);

        var envHost = Environment.GetEnvironmentVariable("POSTGRES_HOST");
        var envPort = Environment.GetEnvironmentVariable("POSTGRES_PORT");
        var envDb = Environment.GetEnvironmentVariable("POSTGRES_DB");
        var envUser = Environment.GetEnvironmentVariable("POSTGRES_USER");
        var envPass = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD");
        var envSsl = Environment.GetEnvironmentVariable("POSTGRES_SSLMODE");
        var envTimeout = Environment.GetEnvironmentVariable("POSTGRES_COMMAND_TIMEOUT");

        if (!string.IsNullOrWhiteSpace(envHost)) cb.Host = envHost;
        else if (string.IsNullOrWhiteSpace(cb.Host)) cb.Host = "jellyfin";

        if (int.TryParse(envPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)) cb.Port = port;
        else if (cb.Port <= 0) cb.Port = 5432;

        if (!string.IsNullOrWhiteSpace(envDb)) cb.Database = envDb;
        else if (string.IsNullOrWhiteSpace(cb.Database)) cb.Database = "jellyfin";

        if (!string.IsNullOrWhiteSpace(envUser)) cb.Username = envUser;
        else if (string.IsNullOrWhiteSpace(cb.Username)) cb.Username = "jellyfin";

        if (!string.IsNullOrWhiteSpace(envPass)) cb.Password = envPass;
        if (string.IsNullOrEmpty(cb.Password)) throw new InvalidOperationException("PostgreSQL password must be provided via POSTGRES_PASSWORD or database.xml");

        if (!string.IsNullOrWhiteSpace(envSsl) && Enum.TryParse<SslMode>(envSsl, true, out var sslMode)) cb.SslMode = sslMode;
        if (int.TryParse(envTimeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cmdTimeout)) cb.CommandTimeout = cmdTimeout;
        if (cb.GssEncryptionMode == GssEncryptionMode.Prefer) cb.GssEncryptionMode = GssEncryptionMode.Disable;

        cb.Pooling = true;
        if (cb.MinPoolSize < 10) cb.MinPoolSize = 10;
        if (cb.MaxPoolSize == 100) cb.MaxPoolSize = 50;
        if (cb.CommandTimeout == 30) cb.CommandTimeout = 120;
        if (string.IsNullOrEmpty(cb.Options))
        {
            var opts = new List<string>();
            var envJit = Environment.GetEnvironmentVariable("POSTGRES_JIT");
            var envSync = Environment.GetEnvironmentVariable("POSTGRES_SYNCHRONOUS_COMMIT");
            if (!string.Equals(envJit, "on", StringComparison.OrdinalIgnoreCase) && !string.Equals(envJit, "true", StringComparison.OrdinalIgnoreCase)) opts.Add("-c jit=off");
            if (!string.Equals(envSync, "on", StringComparison.OrdinalIgnoreCase) && !string.Equals(envSync, "true", StringComparison.OrdinalIgnoreCase)) opts.Add("-c synchronous_commit=off");
            if (opts.Count > 0) cb.Options = string.Join(' ', opts);
        }

        if (GetCustomDatabaseOption(options, "IncludeErrorDetail", e => e.Equals(bool.TrueString, StringComparison.OrdinalIgnoreCase), () => false)) cb.IncludeErrorDetail = true;
        if (GetCustomDatabaseOption(options, "LogParameters", e => e.Equals(bool.TrueString, StringComparison.OrdinalIgnoreCase), () => false)) cb.LogParameters = true;

        return cb;
    }

    private sealed class UtcDateTimeConverter : ValueConverter<DateTime, DateTime>
    {
        public UtcDateTimeConverter()
            : base(
                v => v.Kind == DateTimeKind.Utc ? v : (v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc)),
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
        {
        }
    }

    private sealed class ForceSplitQueryInterceptor : IQueryExpressionInterceptor
    {
        public static readonly ForceSplitQueryInterceptor Instance = new();

        private static readonly MethodInfo AsSingleQueryMethod = typeof(RelationalQueryableExtensions)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == nameof(RelationalQueryableExtensions.AsSingleQuery) && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);

        public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
        {
            var outermostTake = FindOutermostTake(queryExpression);
            var analyzer = new QueryAnalyzerVisitor();
            analyzer.Visit(queryExpression);

            var useSingleQuery = outermostTake is not null && analyzer.IncludeCount is >= 2 and <= 4 && !analyzer.HasHeavyInclude;
            return new AdaptiveQueryVisitor(useSingleQuery, useSingleQuery ? outermostTake : null).Visit(queryExpression);
        }

        private static MethodCallExpression? FindOutermostTake(Expression root)
        {
            for (var current = root as MethodCallExpression;
                 current is not null && current.Arguments.Count > 0;
                 current = current.Arguments[0] as MethodCallExpression)
            {
                if (current.Method.DeclaringType == typeof(Queryable) &&
                    current.Method.Name == nameof(Queryable.Take) &&
                    current.Type.IsGenericType)
                {
                    var elementType = current.Type.GetGenericArguments()[0];
                    if (elementType.IsClass && elementType != typeof(string))
                    {
                        return current;
                    }
                }
            }

            return null;
        }

        private sealed class QueryAnalyzerVisitor : ExpressionVisitor
        {
            public int IncludeCount { get; private set; }

            public bool HasHeavyInclude { get; private set; }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions) &&
                    (node.Method.Name == nameof(EntityFrameworkQueryableExtensions.Include) ||
                     node.Method.Name == nameof(EntityFrameworkQueryableExtensions.ThenInclude)))
                {
                    IncludeCount++;
                    if (node.Arguments.Count > 1)
                    {
                        var nav = node.Arguments[1].ToString();
                        if (nav.Contains("MediaStream", StringComparison.OrdinalIgnoreCase) ||
                            nav.Contains("Chapter", StringComparison.OrdinalIgnoreCase) ||
                            nav.Contains("Trickplay", StringComparison.OrdinalIgnoreCase) ||
                            nav.Contains("People", StringComparison.OrdinalIgnoreCase) ||
                            nav.Contains("ItemValue", StringComparison.OrdinalIgnoreCase) ||
                            nav.Contains("Attachment", StringComparison.OrdinalIgnoreCase))
                        {
                            HasHeavyInclude = true;
                        }
                    }
                }

                return base.VisitMethodCall(node);
            }
        }

        private sealed class AdaptiveQueryVisitor : ExpressionVisitor
        {
            private readonly bool _useSingleQuery;
            private readonly MethodCallExpression? _targetTake;

            public AdaptiveQueryVisitor(bool useSingleQuery, MethodCallExpression? targetTake)
            {
                _useSingleQuery = useSingleQuery;
                _targetTake = targetTake;
            }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method.Name == nameof(RelationalQueryableExtensions.AsSingleQuery) &&
                    node.Method.DeclaringType == typeof(RelationalQueryableExtensions))
                {
                    return _useSingleQuery ? base.VisitMethodCall(node) : Visit(node.Arguments[0]);
                }

                if (node.Method.Name == nameof(DbFunctionsExtensions.Like) &&
                    node.Method.DeclaringType == typeof(DbFunctionsExtensions))
                {
                    var paramTypes = node.Method.GetParameters().Select(p => p.ParameterType).ToArray();
                    var ilike = typeof(NpgsqlDbFunctionsExtensions).GetMethod(nameof(NpgsqlDbFunctionsExtensions.ILike), paramTypes);
                    if (ilike is not null)
                    {
                        return Expression.Call(null, ilike, Visit(node.Arguments));
                    }
                }

                if (_targetTake is not null && ReferenceEquals(node, _targetTake))
                {
                    var elementType = node.Type.GetGenericArguments()[0];
                    var visitedTake = base.VisitMethodCall(node);
                    return Expression.Call(AsSingleQueryMethod.MakeGenericMethod(elementType), visitedTake);
                }

                return base.VisitMethodCall(node);
            }
        }
    }

    /// <summary>
    /// Whether the newest migration of this plugin has run. An unreachable server counts as current: the optimisations log
    /// that and retry by themselves.
    /// </summary>
    private bool IsSchemaCurrent(string connectionString)
    {
        try
        {
            using var conn = new NpgsqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT to_regclass('public.\"__EFMigrationsHistory\"') IS NOT NULL";
            if (cmd.ExecuteScalar() is not true)
            {
                return false;
            }

            cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM public.\"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id)";
            cmd.Parameters.AddWithValue("id", LatestMigrationId);
            return cmd.ExecuteScalar() is true;
        }
        catch (NpgsqlException ex)
        {
            _logger.LogDebug(ex, "[PgSQL] Could not read the migration history");
            return true;
        }
    }

    private async Task OptimizeAfterMigrationsAsync(string connectionString)
    {
        _logger.LogInformation("[PgSQL] Database is new or older than this plugin; triggers and indexes are added once Jellyfin has set it up.");
        for (var waited = 0; waited < 3600; waited += 5)
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (IsSchemaCurrent(connectionString))
            {
                // The guards may hold a failed attempt from while the tables were missing.
                Interlocked.Exchange(ref _nextCoreAttemptTicks, 0);
                EnsurePostgresOptimizations(connectionString, runIndexesInBackground: true);
                return;
            }
        }

        _logger.LogWarning("[PgSQL] Migrations did not finish within an hour; triggers and indexes will be added by the next \"Optimize database\" run or restart.");
    }

    private bool EnsurePostgresOptimizations(string connectionString, bool runIndexesInBackground = true)
    {
        if (Volatile.Read(ref _coreOptState) == 2)
        {
            if (runIndexesInBackground) { _ = EnsurePostgresIndexesAsync(connectionString); }
            return true;
        }

        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _nextCoreAttemptTicks))
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _coreOptState, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            using var conn = new NpgsqlConnection(connectionString);
            conn.Open();

            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.CommandText = "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'BaseItemProviders');";
                if (checkCmd.ExecuteScalar() is not true)
                {
                    Interlocked.Exchange(ref _nextCoreAttemptTicks, DateTime.UtcNow.AddSeconds(5).Ticks);
                    Volatile.Write(ref _coreOptState, 0);
                    return false;
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandTimeout = 120;
                cmd.CommandText = @"
                    DO $$
                    BEGIN
                        -- Other builds of this plugin create these two with named parameters, which OR REPLACE refuses to change (42P13).
                        IF to_regprocedure('public.uuid_smaller(uuid, uuid)') IS NULL THEN
                            CREATE FUNCTION public.uuid_smaller(uuid, uuid) RETURNS uuid LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS 'SELECT CASE WHEN $1 < $2 THEN $1 ELSE $2 END';
                        END IF;
                        IF to_regprocedure('public.uuid_larger(uuid, uuid)') IS NULL THEN
                            CREATE FUNCTION public.uuid_larger(uuid, uuid) RETURNS uuid LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS 'SELECT CASE WHEN $1 > $2 THEN $1 ELSE $2 END';
                        END IF;
                    END $$;
                    CREATE OR REPLACE FUNCTION public.min_uuid_state(uuid, uuid) RETURNS uuid LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS 'SELECT CASE WHEN $1 < $2 THEN $1 ELSE $2 END';
                    CREATE OR REPLACE FUNCTION public.max_uuid_state(uuid, uuid) RETURNS uuid LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS 'SELECT CASE WHEN $1 > $2 THEN $1 ELSE $2 END';

                    CREATE OR REPLACE FUNCTION public.trg_fn_clean_duplicate_providers() RETURNS TRIGGER AS $$
                    BEGIN
                        PERFORM pg_advisory_xact_lock(hashtext(NEW.""ItemId""::text), hashtext(NEW.""ProviderId""));
                        DELETE FROM public.""BaseItemProviders"" WHERE ""ItemId"" = NEW.""ItemId"" AND ""ProviderId"" = NEW.""ProviderId"";
                        RETURN NEW;
                    END; $$ LANGUAGE plpgsql;

                    CREATE OR REPLACE FUNCTION public.trg_fn_clean_duplicate_keyframedata() RETURNS TRIGGER AS $$
                    BEGIN
                        PERFORM pg_advisory_xact_lock(hashtext(NEW.""ItemId""::text), 1);
                        DELETE FROM public.""KeyframeData"" WHERE ""ItemId"" = NEW.""ItemId"";
                        RETURN NEW;
                    END; $$ LANGUAGE plpgsql;

                    CREATE OR REPLACE FUNCTION public.trg_fn_clean_duplicate_userdata() RETURNS TRIGGER AS $$
                    BEGIN
                        PERFORM pg_advisory_xact_lock(hashtext(NEW.""ItemId""::text || NEW.""CustomDataKey""), hashtext(NEW.""UserId""::text));
                        DELETE FROM public.""UserData"" WHERE ""ItemId"" = NEW.""ItemId"" AND ""UserId"" = NEW.""UserId"" AND ""CustomDataKey"" = NEW.""CustomDataKey"";
                        RETURN NEW;
                    END; $$ LANGUAGE plpgsql;

                    DO $$
                    DECLARE
                        tbl RECORD;
                    BEGIN
                        IF coalesce(obj_description('public.trg_fn_clean_duplicate_providers()'::regprocedure, 'pg_proc'), '') <> 'jf_inf_clean_v1' THEN
                            FOR tbl IN
                                SELECT c.table_name,
                                    string_agg(format('%I = CASE WHEN %I = ''-infinity'' THEN ''0001-01-01 00:00:00+00''::%s WHEN %I = ''infinity'' THEN ''9999-12-31 23:59:59.999999+00''::%s ELSE %I END', c.column_name, c.column_name, c.data_type, c.column_name, c.data_type, c.column_name), ', ') AS sets,
                                    string_agg(format('%I IN (''-infinity'', ''infinity'')', c.column_name), ' OR ') AS wheres
                                FROM information_schema.columns c
                                JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name
                                WHERE c.table_schema = 'public' AND t.table_type = 'BASE TABLE' AND c.data_type IN ('timestamp with time zone', 'timestamp without time zone')
                                GROUP BY c.table_name
                            LOOP
                                EXECUTE format('UPDATE public.%I SET %s WHERE %s;', tbl.table_name, tbl.sets, tbl.wheres);
                            END LOOP;
                            COMMENT ON FUNCTION public.trg_fn_clean_duplicate_providers() IS 'jf_inf_clean_v1';
                        END IF;
                        IF NOT EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'min' AND oidvectortypes(proargtypes) = 'uuid') THEN
                            CREATE AGGREGATE public.min(uuid) (SFUNC = public.uuid_smaller, STYPE = uuid, COMBINEFUNC = public.uuid_smaller, SORTOP = <, PARALLEL = SAFE);
                        END IF;
                        IF NOT EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'max' AND oidvectortypes(proargtypes) = 'uuid') THEN
                            CREATE AGGREGATE public.max(uuid) (SFUNC = public.uuid_larger, STYPE = uuid, COMBINEFUNC = public.uuid_larger, SORTOP = >, PARALLEL = SAFE);
                        END IF;
                        IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'KeyframeData') THEN
                            IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_clean_duplicate_keyframedata') THEN
                                CREATE TRIGGER trg_clean_duplicate_keyframedata BEFORE INSERT ON public.""KeyframeData"" FOR EACH ROW EXECUTE FUNCTION public.trg_fn_clean_duplicate_keyframedata();
                            END IF;
                        END IF;
                        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_clean_duplicate_providers') THEN
                            CREATE TRIGGER trg_clean_duplicate_providers BEFORE INSERT ON public.""BaseItemProviders"" FOR EACH ROW EXECUTE FUNCTION public.trg_fn_clean_duplicate_providers();
                        END IF;
                        IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'UserData') THEN
                            IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_clean_duplicate_userdata') THEN
                                CREATE TRIGGER trg_clean_duplicate_userdata BEFORE INSERT ON public.""UserData"" FOR EACH ROW EXECUTE FUNCTION public.trg_fn_clean_duplicate_userdata();
                            END IF;
                            IF NOT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND c.relname = 'UserData' AND c.reloptions IS NOT NULL) THEN
                                ALTER TABLE public.""UserData"" SET (autovacuum_vacuum_scale_factor = 0.02, autovacuum_vacuum_cost_limit = 1000);
                            END IF;
                        END IF;
                    END $$;";
                cmd.ExecuteNonQuery();
            }

            Volatile.Write(ref _coreOptState, 2);
            if (runIndexesInBackground) { _ = EnsurePostgresIndexesAsync(connectionString); }
            return true;
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == "42501")
        {
            Volatile.Write(ref _coreOptState, 2);
            _logger.LogWarning(pgEx, "[PgSQL] Insufficient privileges for automatic PostgreSQL DDL; skipping for this boot.");
            return false;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _nextCoreAttemptTicks, DateTime.UtcNow.AddMinutes(30).Ticks);
            Volatile.Write(ref _coreOptState, 0);
            _logger.LogWarning(ex, "[PgSQL] Could not verify PostgreSQL core optimizations; will retry on the next scheduled database optimisation or restart.");
            return false;
        }
    }

    private Task EnsurePostgresIndexesAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _indexOptState) == 2)
        {
            return Task.CompletedTask;
        }

        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _nextIndexAttemptTicks))
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(ref _indexOptState, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            try
            {
                await using var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

                var invalidIndexes = new List<string>();
                await using (var invCmd = conn.CreateCommand())
                {
                    invCmd.CommandText = @"
                        SELECT c.relname
                        FROM pg_index x
                        JOIN pg_class c ON c.oid = x.indexrelid
                        JOIN pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = 'public'
                          AND NOT x.indisvalid
                          AND NOT EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conindid = x.indexrelid);";
                    await using var reader = await invCmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await reader.ReadAsync().ConfigureAwait(false))
                    {
                        invalidIndexes.Add(reader.GetString(0));
                    }
                }

                foreach (var invalidIdx in invalidIndexes)
                {
                    await using var dropCmd = conn.CreateCommand();
                    dropCmd.CommandTimeout = 600;
                    dropCmd.CommandText = $"DROP INDEX CONCURRENTLY IF EXISTS public.\"{invalidIdx.Replace("\"", "\"\"", StringComparison.Ordinal)}\";";
                    await dropCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    _logger.LogWarning("[PgSQL] Dropped invalid index {IndexName} so it can be rebuilt cleanly.", invalidIdx);
                }

                (string Table, string Sql)[] indexDefinitions =
                {
                    ("PeopleBaseItemMap", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_peoplebaseitemmap_people_item ON public.""PeopleBaseItemMap"" (""PeopleId"", ""ItemId"");"),
                    ("AncestorIds", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_ancestorids_parent_item ON public.""AncestorIds"" (""ParentItemId"", ""ItemId"");"),
                    ("BaseItems", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS ""IX_BaseItems_ExtraType_OwnerId"" ON public.""BaseItems"" (""ExtraType"", ""OwnerId"") WHERE ""ExtraType"" IS NOT NULL;"),
                    ("BaseItems", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS ""IX_BaseItems_OwnerId"" ON public.""BaseItems"" (""OwnerId"") WHERE ""OwnerId"" IS NOT NULL;"),
                    ("BaseItems", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_baseitems_type_name ON public.""BaseItems"" (""Type"", ""Name"");"),
                    ("MediaSegments", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_mediasegments_item_type ON public.""MediaSegments"" (""ItemId"", ""Type"");"),
                    ("Peoples", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_peoples_lower_name_type ON public.""Peoples"" (lower(""Name""), ""PersonType"");"),
                    ("BaseItems", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_baseitems_seasonid ON public.""BaseItems"" (""SeasonId"", ""IsVirtualItem"") WHERE (""SeasonId"" IS NOT NULL);"),
                    ("BaseItems", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_baseitems_sortname_id ON public.""BaseItems"" (""SortName"" NULLS FIRST, ""Id"" NULLS FIRST) INCLUDE (""Type"", ""IsVirtualItem"", ""MediaType"", ""IsFolder"");"),
                    ("BaseItems", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_baseitems_id_sortkeys ON public.""BaseItems"" (""Id"") INCLUDE (""SortName"", ""Name"");"),
                    ("BaseItemProviders", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_baseitemproviders_pair ON public.""BaseItemProviders"" (((""ProviderId"" || ':') || ""ProviderValue""), ""ItemId"");"),
                    ("BaseItems", @"CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_baseitems_dedup_cover_v2 ON public.""BaseItems"" (""TopParentId"", ""IsVirtualItem"", ""Type"", ""PresentationUniqueKey"") INCLUDE (""Id"", ""PrimaryVersionId"", ""SeriesId"") WHERE (""OwnerId"" IS NULL OR ""ExtraType"" IS NOT NULL);")
                };

                foreach (var (tableName, indexSql) in indexDefinitions)
                {
                    await using (var tblCmd = conn.CreateCommand())
                    {
                        tblCmd.CommandText = $"SELECT to_regclass('public.\"{tableName}\"') IS NOT NULL;";
                        if (await tblCmd.ExecuteScalarAsync().ConfigureAwait(false) is not true)
                        {
                            continue;
                        }
                    }

                    await using var idxCmd = conn.CreateCommand();
                    idxCmd.CommandTimeout = 1800;
                    idxCmd.CommandText = indexSql;
                    await idxCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                await using (var statCmd = conn.CreateCommand())
                {
                    statCmd.CommandTimeout = 120;
                    statCmd.CommandText = @"CREATE STATISTICS IF NOT EXISTS public.stat_baseitems_dedup (ndistinct, dependencies, mcv) ON ""TopParentId"", ""IsVirtualItem"", ""Type"", ""PresentationUniqueKey"" FROM public.""BaseItems"";";
                    await statCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                Volatile.Write(ref _indexOptState, 2);
                _logger.LogInformation("[PgSQL] Verified PostgreSQL triggers, UUID aggregates, autovacuum settings, and composite indexes.");
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _indexOptState, 0);
                throw;
            }
            catch (PostgresException pgEx) when (pgEx.SqlState == "42501")
            {
                Volatile.Write(ref _indexOptState, 2);
                _logger.LogWarning(pgEx, "[PgSQL] Insufficient privileges for automatic PostgreSQL index verification; skipping for this boot.");
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _nextIndexAttemptTicks, DateTime.UtcNow.AddMinutes(30).Ticks);
                Volatile.Write(ref _indexOptState, 0);
                _logger.LogWarning(ex, "[PgSQL] Could not verify PostgreSQL indexes; will retry on the next scheduled database optimisation or restart.");
            }
        }, cancellationToken);
    }
}
