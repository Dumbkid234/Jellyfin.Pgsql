using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Collects Jellyfin's "delete every unused ItemValues row" statements into one safe background run.
/// </summary>
/// <remarks>
/// Jellyfin checks all ItemValues for unused rows on every item deletion (~42 ms each, 100,000 times in 6 days, almost
/// always deleting nothing). On PostgreSQL it can also pick a value another save is linking right now: the delete waits
/// for that save, does not look again, and <c>ON DELETE CASCADE</c> then silently drops the new link. The statement is
/// answered with "0 rows" and one cleanup runs up to a minute later on its own connection. It locks the unused rows with
/// <c>SKIP LOCKED</c> (skipping any value a save holds), then re-checks them in a second statement before deleting; a
/// save that wants a locked value waits and re-creates it. Unused values are invisible to Jellyfin's listings meanwhile.
/// </remarks>
internal sealed class OrphanItemValueCleanup : DbCommandInterceptor
{
    public static readonly OrphanItemValueCleanup Instance = new();

    private const string PickSql =
        "SELECT i.\"ItemValueId\" FROM \"ItemValues\" AS i WHERE NOT EXISTS (SELECT 1 FROM \"ItemValuesMap\" AS m WHERE m.\"ItemValueId\" = i.\"ItemValueId\") " +
        "FOR UPDATE OF i SKIP LOCKED";

    private const string DeleteSql =
        "DELETE FROM \"ItemValues\" AS i WHERE i.\"ItemValueId\" = ANY(@ids) " +
        "AND NOT EXISTS (SELECT 1 FROM \"ItemValuesMap\" AS m WHERE m.\"ItemValueId\" = i.\"ItemValueId\")";

    private static readonly Regex OrphanDelete = new(
        "^\\s*DELETE FROM \"ItemValues\" AS i\\s+WHERE NOT EXISTS \\(\\s*SELECT 1\\s+FROM \"ItemValuesMap\" AS i0\\s+" +
        "WHERE i\\.\"ItemValueId\" = i0\\.\"ItemValueId\"\\s*\\)\\s*;?\\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private string? _connectionString;
    private ILogger? _logger;
    private int _scheduled;

    private OrphanItemValueCleanup()
    {
    }

    /// <summary>
    /// Gets or sets how long deletions are collected before the cleanup runs.
    /// </summary>
    internal TimeSpan Delay { get; set; } = TimeSpan.FromSeconds(60);

    public void Configure(string connectionString, ILogger logger)
    {
        _logger = logger;
        Volatile.Write(ref _connectionString, connectionString);
    }

    /// <inheritdoc/>
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        => TryDefer(command) ? InterceptionResult<int>.SuppressWithResult(0) : result;

    /// <inheritdoc/>
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(TryDefer(command) ? InterceptionResult<int>.SuppressWithResult(0) : result);

    /// <summary>
    /// Deletes unused values now.
    /// </summary>
    /// <param name="connectionString">The database to clean.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of values deleted.</returns>
    public static async Task<int> RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<Guid>();
        await using (var pick = new NpgsqlCommand(PickSql, connection, transaction))
        await using (var reader = await pick.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        if (ids.Count == 0)
        {
            return 0;
        }

        int deleted;
        await using (var delete = new NpgsqlCommand(DeleteSql, connection, transaction))
        {
            delete.Parameters.AddWithValue("ids", ids.ToArray());
            deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    private bool TryDefer(DbCommand command)
    {
        var connectionString = Volatile.Read(ref _connectionString);
        if (connectionString is null
            || !command.CommandText.Contains("DELETE FROM \"ItemValues\"", StringComparison.Ordinal)
            || !OrphanDelete.IsMatch(command.CommandText))
        {
            return false;
        }

        if (Interlocked.Exchange(ref _scheduled, 1) == 0)
        {
            _ = Task.Run(() => RunLaterAsync(connectionString));
        }

        return true;
    }

    private async Task RunLaterAsync(string connectionString)
    {
        try
        {
            await Task.Delay(Delay).ConfigureAwait(false);

            // Cleared first: a deletion arriving while this runs schedules the next one.
            Interlocked.Exchange(ref _scheduled, 0);
            var deleted = await RunAsync(connectionString, CancellationToken.None).ConfigureAwait(false);
            if (deleted > 0)
            {
                _logger?.LogDebug("[PgSQL] Removed {Count} unused item value(s)", deleted);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _scheduled, 0);
            _logger?.LogWarning(ex, "[PgSQL] Unused item value cleanup failed; the next item deletion or \"Optimize database\" run retries it");
        }
    }
}
