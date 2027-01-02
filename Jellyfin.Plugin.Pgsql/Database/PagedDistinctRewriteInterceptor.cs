using System;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Rewrites Jellyfin's paged full-row DISTINCT item queries into "sort the keys, then fetch the page".
/// </summary>
/// <remarks>
/// Jellyfin pages library listings with
/// <c>SELECT b0.* FROM (SELECT DISTINCT b.* FROM "BaseItems" AS b WHERE ...) AS b0 ORDER BY ... LIMIT x OFFSET y</c>.
/// PostgreSQL cannot see that the DISTINCT is a no-op (every row carries the primary key <c>Id</c>), so it hashes and
/// sorts every matching full row (~1.5 KB each, including <c>Data</c>/<c>Overview</c>) to return one page: on a
/// 228k-item library that was ~1.2 s and ~60 MB of temp files per page (480 GB of temp writes in 4 days).
/// The rewrite sorts only <c>Id</c> plus the ORDER BY columns, takes the page of keys, then joins back the 100 full
/// rows: identical rows in identical order. With <c>idx_baseitems_sortname_id</c> the key sort becomes an index-only
/// ordered scan (1.2 s -> ~10 ms at OFFSET 40000, ~1 ms on page 1).
/// The split-query siblings of such a page (images, user data, linked children, ...) embed the same DISTINCT page as a
/// nested subquery; there only the no-op <c>DISTINCT</c> keyword is removed (<see cref="TryDropNoOpDistinct"/>).
/// Only this exact shape is touched: the inner query must select <c>b."Id"</c> and the same plain columns as the outer
/// query from <c>"BaseItems" AS b</c> with no join, the WHERE must not reference the outer alias, and ORDER BY must be
/// plain <c>b0</c> columns. Anything else (or any parse doubt) passes through unchanged.
/// </remarks>
internal sealed class PagedDistinctRewriteInterceptor : DbCommandInterceptor
{
    public static readonly PagedDistinctRewriteInterceptor Instance = new();

    private const string Col = "\"[A-Za-z0-9_]+\"";
    private const string OrderItem = "b0\\." + Col + "(?: (?:ASC|DESC))?(?: NULLS (?:FIRST|LAST))?";

    private static readonly Regex Shape = new(
        "^SELECT (?<outer>b0\\.\"Id\"(?:, b0\\." + Col + ")*)\\s+" +
        "FROM \\(\\s+SELECT DISTINCT (?<inner>b\\.\"Id\"(?:, b\\." + Col + ")*)\\s+" +
        "FROM \"BaseItems\" AS b\\s+" +
        "(?<where>WHERE .+?)\\s*\\) AS b0\\s+" +
        "ORDER BY (?<order>" + OrderItem + "(?:, " + OrderItem + ")*)\\s+" +
        "(?<page>LIMIT \\S+(?:\\s+OFFSET \\S+)?|OFFSET \\S+(?:\\s+LIMIT \\S+)?)\\s*;?\\s*$",
        RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    // A DISTINCT over b."Id" plus plain BaseItems columns, read from BaseItems alone (WHERE follows the alias directly,
    // so there is no join), can never remove a row: Id is the primary key. Only the DISTINCT keyword is dropped.
    private static readonly Regex NoOpDistinct = new(
        "SELECT DISTINCT (?=b\\.\"Id\"(?:, b\\." + Col + ")*\\s+FROM \"BaseItems\" AS b\\s+WHERE )",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex OrderColumn = new(
        "b0\\.(?<col>" + Col + ")",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private PagedDistinctRewriteInterceptor()
    {
    }

    /// <inheritdoc/>
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Rewrite(command);
        return result;
    }

    /// <inheritdoc/>
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Rewrite(command);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc/>
    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Rewrite(command);
        return result;
    }

    /// <inheritdoc/>
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Rewrite(command);
        return ValueTask.FromResult(result);
    }

    private static void Rewrite(DbCommand command)
    {
        if (PeopleQueryRewrite.TryRewrite(command))
        {
            return;
        }

        var fenced = DescendantCheckFence.TryRewrite(command.CommandText);
        var rewritten = TryRewrite(fenced ?? command.CommandText) ?? fenced;
        rewritten = GroupedWinnersCte.TryRewrite(rewritten ?? command.CommandText) ?? rewritten;
        if (rewritten is not null)
        {
            command.CommandText = rewritten;
        }
    }

    /// <summary>Returns the rewritten SQL, or <c>null</c> when nothing in the text is one of the handled shapes.</summary>
    internal static string? TryRewrite(string? sql)
    {
        return TryRewritePage(sql)
            ?? TryDropNoOpDistinct(sql)
            ?? GroupedListingRewrite.TryRewriteCount(sql)
            ?? GroupedListingRewrite.TryRewritePage(sql);
    }

    /// <summary>
    /// Drops the no-op <c>DISTINCT</c> from every full-row BaseItems subquery, wherever it sits. EF's split queries for
    /// a paged listing (images, user data, linked children, provider ids, ...) each embed the same
    /// <c>(SELECT DISTINCT b."Id", ... FROM "BaseItems" AS b WHERE ...) AS b0 ORDER BY ... LIMIT</c> page, which the
    /// whole-statement rewrite cannot reach. Without the DISTINCT PostgreSQL flattens the subquery and walks
    /// <c>idx_baseitems_sortname_id</c> to the page (699 ms -> 16.6 ms at OFFSET 66700, same rows).
    /// </summary>
    internal static string? TryDropNoOpDistinct(string? sql)
    {
        if (sql is null
            || !sql.Contains("SELECT DISTINCT b.\"Id\"", StringComparison.Ordinal)
            || !sql.Contains("FROM \"BaseItems\" AS b", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var result = NoOpDistinct.Replace(sql, "SELECT ");
            return ReferenceEquals(result, sql) || string.Equals(result, sql, StringComparison.Ordinal) ? null : result;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Returns the rewritten SQL, or <c>null</c> when the text isn't exactly the paged full-row DISTINCT shape.</summary>
    internal static string? TryRewritePage(string? sql)
    {
        // cheap pre-checks before the regex
        if (sql is null
            || !sql.StartsWith("SELECT b0.\"Id\"", StringComparison.Ordinal)
            || !sql.Contains("SELECT DISTINCT b.\"Id\"", StringComparison.Ordinal)
            || !sql.Contains("FROM \"BaseItems\" AS b", StringComparison.Ordinal)
            || !sql.Contains(") AS b0", StringComparison.Ordinal))
        {
            return null;
        }

        Match m;
        try
        {
            m = Shape.Match(sql);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (!m.Success)
        {
            return null;
        }

        var where = m.Groups["where"].Value;
        var outerCols = m.Groups["outer"].Value.Replace("b0.", string.Empty, StringComparison.Ordinal);
        var innerCols = m.Groups["inner"].Value.Replace("b.", string.Empty, StringComparison.Ordinal);

        // same full projection on both levels, nothing in WHERE that reaches the outer query or another table alias
        // named like ours, and no joins hidden before WHERE (the regex already requires FROM "BaseItems" AS b WHERE)
        if (!string.Equals(outerCols, innerCols, StringComparison.Ordinal)
            || where.Contains("b0.", StringComparison.Ordinal)
            || where.Contains("k__.", StringComparison.Ordinal))
        {
            return null;
        }

        var order = m.Groups["order"].Value;
        var orderCols = OrderColumn.Matches(order).Select(x => x.Groups["col"].Value).ToList();
        if (orderCols.Count == 0)
        {
            return null;
        }

        var keyCols = string.Join(", ", orderCols.Prepend("\"Id\"").Distinct(StringComparer.Ordinal).Select(c => "b." + c));
        var innerOrder = order.Replace("b0.", "b.", StringComparison.Ordinal);
        var outerOrder = order.Replace("b0.", "k__.", StringComparison.Ordinal);

        return "SELECT " + m.Groups["outer"].Value + "\n"
            + "FROM \"BaseItems\" AS b0\n"
            + "INNER JOIN (\n"
            + "    SELECT " + keyCols + "\n"
            + "    FROM \"BaseItems\" AS b\n"
            + "    " + where + "\n"
            + "    ORDER BY " + innerOrder + "\n"
            + "    " + m.Groups["page"].Value + "\n"
            + ") AS k__ ON b0.\"Id\" = k__.\"Id\"\n"
            + "ORDER BY " + outerOrder;
    }
}
