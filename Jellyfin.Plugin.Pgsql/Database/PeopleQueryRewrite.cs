using System;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Fences the correlated <c>EXISTS</c> checks in Jellyfin's people queries (person search, favourite people) so they are
/// evaluated per candidate person instead of for the whole library.
/// </summary>
/// <remarks>
/// Jellyfin filters people with <c>EXISTS (SELECT 1 FROM "PeopleBaseItemMap" AS p0 WHERE p0."PeopleId" = p."Id" AND EXISTS
/// (SELECT 1 FROM "BaseItems" AS b WHERE &lt;library and parental filters&gt; AND b."Id" = p0."ItemId"))</c> and
/// <c>EXISTS (SELECT 1 FROM "BaseItems" AS b0 WHERE b0."Type" = @t AND b0."Name" = p."Name")</c>. PostgreSQL turns both into
/// semi-joins and, misjudging how few people match the search, first builds every visible (person, item) pair
/// (877,712 rows) and every person name (116k) before looking at the search term: ~0.6 s even for a search with no hits.
/// Adding <c>OFFSET 0</c> inside those subqueries (which never changes an <c>EXISTS</c> result) keeps them as per-row checks
/// on the people that actually match: person search 650 ms -> 35 ms ('LOOK BACK'), 1,123 ms -> 58 ms ('SMITH'), 1,230 ms
/// -> 612 ms ('AN', 27k matches); its count 741 ms -> 88 ms; favourite people 615 ms -> 2.4 ms. Identical results.
/// A one-character search ('A', ~half of all people) is slower that way, so a search term shorter than 2 characters is
/// left alone.
/// </remarks>
internal static class PeopleQueryRewrite
{
    private const string Param = @"(?:@[A-Za-z_][A-Za-z0-9_]*|\$\d+)";

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    // ... AND b."Id" = p0."ItemId")) : end of the item check inside the person-item EXISTS
    private static readonly Regex ItemExists = new(
        @"AND (b\d*)\.""Id"" = (p\d+)\.""ItemId""\)\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    // WHERE b0."Type" = @t AND b0."Name" = p."Name") : the person-item-exists-by-name EXISTS
    private static readonly Regex NameExists = new(
        @"(WHERE (b\d*)\.""Type"" = " + Param + @" AND \2\.""Name"" = (p\d*)\.""Name"")\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex Like = new(
        @"upper\(p\.""Name""\) LIKE (?<prm>" + Param + ")",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    /// <summary>Rewrites a command's people query in place; returns whether it did.</summary>
    internal static bool TryRewrite(DbCommand command)
    {
        var sql = command.CommandText;
        var rewritten = TryRewrite(sql, name => ParameterValue(command, name));
        if (rewritten is null)
        {
            return false;
        }

        command.CommandText = rewritten;
        return true;
    }

    /// <summary>The fenced SQL, or <c>null</c> when the text isn't a people query of the handled shape.</summary>
    internal static string? TryRewrite(string? sql, Func<string, object?> parameterValue)
    {
        if (sql is null
            || !sql.Contains("FROM \"Peoples\" AS p", StringComparison.Ordinal)
            || !sql.Contains("\"PeopleBaseItemMap\"", StringComparison.Ordinal)
            || sql.Contains("OFFSET 0)", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var like = Like.Match(sql);
            if (like.Success)
            {
                // a one-character search matches about half of all people: per-person checks lose there
                var term = parameterValue(like.Groups["prm"].Value) as string;
                if (term is null || term.Count(c => c != '%' && c != '_' && !char.IsWhiteSpace(c)) < 2)
                {
                    return null;
                }
            }

            var items = ItemExists.Count(sql);
            var names = NameExists.Count(sql);
            if (items == 0 || items != names)
            {
                return null;
            }

            var result = ItemExists.Replace(sql, "AND $1.\"Id\" = $2.\"ItemId\" OFFSET 0) OFFSET 0)");
            result = NameExists.Replace(result, "$1 OFFSET 0)");
            return result;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static object? ParameterValue(DbCommand command, string token)
    {
        try
        {
            if (token.StartsWith('$') && int.TryParse(token.AsSpan(1), out var pos))
            {
                return pos >= 1 && pos <= command.Parameters.Count ? command.Parameters[pos - 1].Value : null;
            }

            var name = token.TrimStart('@');
            foreach (DbParameter p in command.Parameters)
            {
                if (string.Equals(p.ParameterName.TrimStart('@'), name, StringComparison.Ordinal))
                {
                    return p.Value;
                }
            }
        }
        catch (ArgumentException)
        {
        }

        return null;
    }
}
