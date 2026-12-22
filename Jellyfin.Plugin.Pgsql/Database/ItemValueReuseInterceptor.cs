using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Makes concurrent item saves share genres, tags, studios and artists instead of failing on each other.
/// </summary>
/// <remarks>
/// Jellyfin saves an item by reading which <c>ItemValues</c> rows exist and inserting the missing ones under a new id.
/// SQLite runs one writer at a time; on PostgreSQL two saves can both find a tag missing. The second insert then fails
/// on <c>IX_ItemValues_Type_Value</c> (23505), saves adding several values in different orders deadlock (40P01), and a
/// value removed by the orphan cleanup after the read fails <c>FK_ItemValuesMap_ItemValues_ItemValueId</c> (23503). Each
/// time the whole item update is lost. Just before EF writes, this interceptor, inside the save's own transaction:
/// inserts the new values in one fixed order with <c>ON CONFLICT DO NOTHING</c>, reads back whichever id won under
/// <c>FOR KEY SHARE</c> (so the cleanup can't remove it before commit), and points the item's links at that id.
/// Saves that add no value links are untouched.
/// </remarks>
internal sealed class ItemValueReuseInterceptor : SaveChangesInterceptor
{
    public static readonly ItemValueReuseInterceptor Instance = new();

    private const int MaxRounds = 10;
    private const string SavepointName = "pgsql_item_values";

    private const string InsertSql =
        "INSERT INTO \"ItemValues\" (\"ItemValueId\", \"Type\", \"Value\", \"CleanValue\") " +
        "SELECT i, t, v, c FROM unnest(@ids, @types, @values, @cleans) AS n(i, t, v, c) " +
        "ORDER BY t, v COLLATE \"C\" ON CONFLICT (\"Type\", \"Value\") DO NOTHING";

    private const string SelectSql =
        "SELECT x.\"ItemValueId\", x.\"Type\", x.\"Value\" FROM \"ItemValues\" AS x " +
        "WHERE (x.\"Type\", x.\"Value\") IN (SELECT t, v FROM unnest(@types, @values) AS n(t, v)) FOR KEY SHARE OF x";

    private ItemValueReuseInterceptor()
    {
    }

    /// <inheritdoc/>
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        var plan = Plan.Create(eventData.Context);
        if (plan is not null)
        {
            // Nothing in here awaits when async is false.
            ResolveAsync(plan, async: false, CancellationToken.None).GetAwaiter().GetResult();
            plan.Apply();
        }

        return result;
    }

    /// <inheritdoc/>
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var plan = Plan.Create(eventData.Context);
        if (plan is not null)
        {
            await ResolveAsync(plan, async: true, cancellationToken).ConfigureAwait(false);
            plan.Apply();
        }

        return result;
    }

    private static async Task ResolveAsync(Plan plan, bool async, CancellationToken cancellationToken)
    {
        // First round: insert only what Jellyfin found missing, then lock and read everything the links need. If a value
        // is still absent (the cleanup removed it in between), undo this round's inserts and start over with the whole
        // set: inserting just the late one would break the fixed order that keeps concurrent saves from deadlocking.
        var toInsert = plan.Values.Where(v => v.IsNew).ToList();
        for (var round = 0; round < MaxRounds; round++)
        {
            var unresolved = plan.Values.ToDictionary(v => (v.Type, v.Value));
            var inserted = toInsert.Count > 0;
            if (toInsert.Count > 0)
            {
                await using var insert = plan.CreateCommand("SAVEPOINT " + SavepointName + "; " + InsertSql);
                insert.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, toInsert.Select(v => v.Id).ToArray());
                insert.Parameters.AddWithValue("types", NpgsqlDbType.Array | NpgsqlDbType.Integer, toInsert.Select(v => v.Type).ToArray());
                insert.Parameters.AddWithValue("values", NpgsqlDbType.Array | NpgsqlDbType.Text, toInsert.Select(v => v.Value).ToArray());
                insert.Parameters.AddWithValue("cleans", NpgsqlDbType.Array | NpgsqlDbType.Text, toInsert.Select(v => v.CleanValue).ToArray());
                _ = async
                    ? await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false)
                    : insert.ExecuteNonQuery();
            }

            // A separate statement: under READ COMMITTED it sees rows other saves committed while the insert waited.
            await using (var select = plan.CreateCommand(SelectSql))
            {
                select.Parameters.AddWithValue("types", NpgsqlDbType.Array | NpgsqlDbType.Integer, unresolved.Values.Select(v => v.Type).ToArray());
                select.Parameters.AddWithValue("values", NpgsqlDbType.Array | NpgsqlDbType.Text, unresolved.Values.Select(v => v.Value).ToArray());
                await using var reader = async
                    ? await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)
                    : select.ExecuteReader();
                while (async ? await reader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read())
                {
                    if (unresolved.Remove((reader.GetInt32(1), reader.GetString(2)), out var value))
                    {
                        value.ActualId = reader.GetGuid(0);
                    }
                }
            }

            if (unresolved.Count == 0)
            {
                return;
            }

            if (inserted)
            {
                await using var undo = plan.CreateCommand("ROLLBACK TO SAVEPOINT " + SavepointName);
                _ = async
                    ? await undo.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false)
                    : undo.ExecuteNonQuery();
            }

            toInsert = plan.Values;
        }

        throw new InvalidOperationException($"[PgSQL] Item values kept disappearing during a save ({MaxRounds} attempts)");
    }

    private sealed class PendingValue
    {
        public required ItemValue Entity { get; init; }

        public required bool IsNew { get; init; }

        public required Guid Id { get; init; }

        public required int Type { get; init; }

        public required string Value { get; init; }

        public required string CleanValue { get; init; }

        public Guid ActualId { get; set; }
    }

    private sealed class Plan
    {
        private readonly DbContext _context;
        private readonly NpgsqlTransaction _transaction;

        private Plan(DbContext context, NpgsqlTransaction transaction, List<PendingValue> values)
        {
            _context = context;
            _transaction = transaction;
            Values = values;
        }

        public List<PendingValue> Values { get; }

        public static Plan? Create(DbContext? context)
        {
            // Outside a transaction the locks would be gone before EF writes; Jellyfin always saves item values inside one.
            if (context?.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction transaction)
            {
                return null;
            }

            return WithoutDetectChanges(context, () =>
            {
                var linkedIds = context.ChangeTracker.Entries<ItemValueMap>()
                    .Where(e => e.State == EntityState.Added)
                    .Select(e => e.Entity.ItemValueId)
                    .ToHashSet();
                var values = context.ChangeTracker.Entries<ItemValue>()
                    .Where(e => e.State == EntityState.Added || (e.State == EntityState.Unchanged && linkedIds.Contains(e.Entity.ItemValueId)))
                    .Select(e => new PendingValue
                    {
                        Entity = e.Entity,
                        IsNew = e.State == EntityState.Added,
                        Id = e.Entity.ItemValueId,
                        Type = (int)e.Entity.Type,
                        Value = e.Entity.Value,
                        CleanValue = e.Entity.CleanValue
                    })
                    .ToList();

                // Two tracked rows for one (Type, Value) can't come from Jellyfin's save; leave anything unexpected to EF.
                return values.Count == 0 || values.DistinctBy(v => (v.Type, v.Value)).Count() != values.Count
                    ? null
                    : new Plan(context, transaction, values);
            });
        }

        public NpgsqlCommand CreateCommand(string sql)
        {
            var command = new NpgsqlCommand(sql, _transaction.Connection, _transaction);
            if (_context.Database.GetCommandTimeout() is { } timeout)
            {
                command.CommandTimeout = timeout;
            }

            return command;
        }

        public void Apply()
        {
            WithoutDetectChanges<object?>(_context, () =>
            {
                var moved = Values.Where(v => v.ActualId != v.Id).ToDictionary(v => v.Id, v => v.ActualId);
                if (moved.Count > 0)
                {
                    var links = _context.ChangeTracker.Entries<ItemValueMap>()
                        .Where(e => e.State == EntityState.Added && moved.ContainsKey(e.Entity.ItemValueId))
                        .Select(e => (e.Entity.ItemId, e.Entity.ItemValueId, Entry: e))
                        .ToList();
                    foreach (var link in links)
                    {
                        link.Entry.State = EntityState.Detached;
                    }

                    foreach (var value in Values.Where(v => moved.ContainsKey(v.Id)))
                    {
                        _context.Entry(value.Entity).State = EntityState.Detached;
                    }

                    foreach (var (itemId, oldId, _) in links)
                    {
                        _context.Set<ItemValueMap>().Add(new ItemValueMap
                        {
                            Item = null!,
                            ItemId = itemId,
                            ItemValue = null!,
                            ItemValueId = moved[oldId]
                        });
                    }
                }

                // Already written by us: EF must not insert these again.
                foreach (var value in Values.Where(v => v.IsNew && !moved.ContainsKey(v.Id)))
                {
                    _context.Entry(value.Entity).State = EntityState.Unchanged;
                }

                return null;
            });
        }

        private static T WithoutDetectChanges<T>(DbContext context, Func<T> action)
        {
            var previous = context.ChangeTracker.AutoDetectChangesEnabled;
            context.ChangeTracker.AutoDetectChangesEnabled = false;
            try
            {
                return action();
            }
            finally
            {
                context.ChangeTracker.AutoDetectChangesEnabled = previous;
            }
        }
    }
}
