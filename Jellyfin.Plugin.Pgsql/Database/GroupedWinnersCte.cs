using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Works out a grouped listing's winners once, before the page is chosen.
/// </summary>
/// <remarks>
/// A grouped listing (see <see cref="GroupedListingRewrite"/>) filters with <c>"Id" IN (SELECT COALESCE(min(...)) ... GROUP BY
/// b0."PresentationUniqueKey")</c>. With the unwatched filters inside, PostgreSQL prices that subquery so high (tens of
/// millions, for work that takes 20 ms) that all ways of joining it look equal within its 1% tolerance, and it may pick the
/// worst: walk all 200k items by name and search the winners again for each (5 s for 100 unwatched series).
/// As <c>WITH g0__ AS MATERIALIZED</c> in front of the statement the subquery is priced on its own, and the page is found by
/// looking up the winners. The subquery is moved only when it mentions no alias from outside itself, so its rows are the same.
/// </remarks>
internal static class GroupedWinnersCte
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex Winners = new(
        @"""Id"" IN \((?=\s*SELECT COALESCE\(min\(b0\.""Id""\) FILTER \(WHERE b0\.""PrimaryVersionId"" IS NULL\), min\(b0\.""Id""\)\)\s+FROM ""BaseItems"" AS b0\s)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    /// <summary>The SQL with its filter lists and grouped winners in front, or <c>null</c> when there are none.</summary>
    internal static string? TryRewrite(string? sql)
    {
        if (sql is null || !sql.StartsWith("SELECT ", StringComparison.Ordinal))
        {
            return null;
        }

        var ctes = new List<string>();
        var body = FilterListsCte.Extract(sql, ctes) ?? sql;
        body = Extract(body, ctes) ?? body;
        return ctes.Count == 0 ? null : "WITH " + string.Join(", ", ctes) + "\n" + body;
    }

    /// <summary>Takes the grouped winners out of the statement, or <c>null</c> when there are none or anything is in doubt.</summary>
    private static string? Extract(string sql, List<string> ctes)
    {
        if (!sql.Contains("GROUP BY b0.\"PresentationUniqueKey\"", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var groups = new List<string>();
            var body = new StringBuilder(sql.Length);
            var from = 0;
            for (var m = Winners.Match(sql); m.Success; m = Winners.Match(sql, from))
            {
                var open = m.Index + m.Length - 1;
                var close = GroupedListingRewrite.FindClose(sql, open);
                if (close < 0)
                {
                    return null;
                }

                var group = sql.Substring(open + 1, close - open - 1).Trim();
                if (!GroupedListingRewrite.IsGroupSubquery(group) || !FilterListsCte.StandsAlone(group))
                {
                    return null;
                }

                var n = groups.IndexOf(group);
                if (n < 0)
                {
                    n = groups.Count;
                    groups.Add(group);
                }

                body.Append(sql, from, open + 1 - from).Append("SELECT g").Append(n).Append("__.\"Id\" FROM g").Append(n).Append("__)");
                from = close + 1;
            }

            if (groups.Count == 0)
            {
                return null;
            }

            body.Append(sql, from, sql.Length - from);
            for (var i = 0; i < groups.Count; i++)
            {
                ctes.Add("g" + i + "__ (\"Id\") AS MATERIALIZED (\n" + groups[i] + "\n)");
            }

            return body.ToString();
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
