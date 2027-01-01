using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Rewrites for Jellyfin's grouped ("collapse versions") library listings.
/// </summary>
/// <remarks>
/// Jellyfin lists library items with alternate versions collapsed as
/// <c>... FROM "BaseItems" AS b WHERE b."Id" IN (SELECT COALESCE(min(b0."Id") FILTER (...), min(b0."Id")) FROM "BaseItems" AS b0
/// WHERE ... GROUP BY b0."PresentationUniqueKey")</c>. PostgreSQL cannot estimate the group count (it assumes 200), so it fetches
/// the full row of every group winner (40,915 episodes in one library) before sorting or counting.
/// <list type="bullet">
/// <item><description><b>Count:</b> every group yields exactly one existing <c>BaseItems</c> id and no id belongs to two groups,
/// so <c>SELECT count(*) FROM "BaseItems" AS b WHERE b."Id" IN (G)</c> equals <c>SELECT count(*) FROM (G)</c>
/// (87 ms -> 26 ms).</description></item>
/// <item><description><b>Page:</b> the page is chosen on the winners' sort keys alone, then only that page's full rows are read
/// (same rows, same order; 185 ms -> 105 ms with <c>idx_baseitems_id_sortkeys</c>, which makes the key lookups index-only).</description></item>
/// </list>
/// Only these exact shapes are touched: the grouping subquery must be the one above, read from <c>"BaseItems" AS b0</c>, end in
/// <c>GROUP BY b0."PresentationUniqueKey"</c>, never mention the outer alias <c>b</c>, and its parentheses must balance.
/// </remarks>
internal static class GroupedListingRewrite
{
    private const string Col = "\"[A-Za-z0-9_]+\"";
    private const string Winner =
        "SELECT COALESCE\\(min\\(b0\\.\"Id\"\\) FILTER \\(WHERE b0\\.\"PrimaryVersionId\" IS NULL\\), min\\(b0\\.\"Id\"\\)\\)\\s+FROM \"BaseItems\" AS b0\\s+WHERE ";

    private const string OrderItem = "b\\." + Col + "(?: (?:ASC|DESC))?(?: NULLS (?:FIRST|LAST))?";

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex CountHead = new(
        "^SELECT count\\(\\*\\)::int\\s+FROM \"BaseItems\" AS b\\s+WHERE b\\.\"Id\" IN \\(\\s*(?=" + Winner + ")",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex PageHead = new(
        "SELECT (?<cols>b\\.\"Id\"(?:, b\\." + Col + ")*)\\s+FROM \"BaseItems\" AS b\\s+WHERE b\\.\"Id\" IN \\(\\s*(?=" + Winner + ")",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex PageTail = new(
        "\\G\\s+ORDER BY (?<order>" + OrderItem + "(?:, " + OrderItem + ")*)\\s+(?<page>LIMIT \\S+(?:\\s+OFFSET \\S+)?|OFFSET \\S+(?:\\s+LIMIT \\S+)?)\\s*\\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex GroupEnd = new(
        "\\sGROUP BY b0\\.\"PresentationUniqueKey\"\\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex OuterAlias = new(
        "(?<![A-Za-z0-9_\"])b\\.\"",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex OrderColumn = new(
        "b\\.(?<col>" + Col + ")",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    /// <summary>Count over grouped winners: counts the groups directly.</summary>
    internal static string? TryRewriteCount(string? sql)
    {
        if (sql is null || !sql.StartsWith("SELECT count(*)::int", StringComparison.Ordinal) || !sql.Contains("GROUP BY b0.\"PresentationUniqueKey\"", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var m = CountHead.Match(sql);
            if (!m.Success)
            {
                return null;
            }

            var open = m.Index + m.Length;
            open = sql.LastIndexOf('(', open - 1);
            var close = FindClose(sql, open);
            if (close < 0 || sql.AsSpan(close + 1).Trim().TrimEnd(';').Length != 0)
            {
                return null;
            }

            var group = sql.Substring(open + 1, close - open - 1);
            if (!IsGroupSubquery(group))
            {
                return null;
            }

            return "SELECT count(*)::int\nFROM (" + group + ") AS g__";
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Paged grouped listing: picks the page on the winners' sort keys, then reads the page's full rows.</summary>
    internal static string? TryRewritePage(string? sql)
    {
        if (sql is null || !sql.Contains("GROUP BY b0.\"PresentationUniqueKey\"", StringComparison.Ordinal) || !sql.Contains("FROM \"BaseItems\" AS b", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var m = PageHead.Match(sql);
            if (!m.Success || PageHead.IsMatch(sql, m.Index + m.Length))
            {
                // none, or more than one candidate: leave it alone
                return null;
            }

            var open = sql.LastIndexOf('(', m.Index + m.Length - 1);
            var close = FindClose(sql, open);
            if (close < 0)
            {
                return null;
            }

            var group = sql.Substring(open + 1, close - open - 1);
            if (!IsGroupSubquery(group))
            {
                return null;
            }

            var tail = PageTail.Match(sql, close + 1);
            if (!tail.Success)
            {
                return null;
            }

            var order = tail.Groups["order"].Value;
            var orderCols = OrderColumn.Matches(order).Select(x => x.Groups["col"].Value).ToList();
            if (orderCols.Count == 0)
            {
                return null;
            }

            var keyCols = string.Join(", ", orderCols.Prepend("\"Id\"").Distinct(StringComparer.Ordinal).Select(c => "k__b." + c));
            var fromStart = sql.IndexOf("FROM \"BaseItems\" AS b", m.Index, StringComparison.Ordinal);
            var tailEnd = tail.Index + tail.Length - 1; // the ')' closing the derived table stays

            var sb = new StringBuilder(sql.Length + 512);
            sb.Append(sql, 0, fromStart)
                .Append("FROM \"BaseItems\" AS b\n")
                .Append("INNER JOIN (\n")
                .Append("    SELECT ").Append(keyCols).Append('\n')
                .Append("    FROM \"BaseItems\" AS k__b\n")
                .Append("    WHERE k__b.\"Id\" IN (").Append(group).Append(")\n")
                .Append("    ORDER BY ").Append(order.Replace("b.", "k__b.", StringComparison.Ordinal))
                .Append(orderCols.Contains("\"Id\"") ? "\n" : ", k__b.\"Id\" NULLS FIRST\n") // items of one name keep one order across pages
                .Append("    ").Append(tail.Groups["page"].Value).Append('\n')
                .Append(") AS k__ ON b.\"Id\" = k__.\"Id\"\n")
                .Append("ORDER BY ").Append(order.Replace("b.", "k__.", StringComparison.Ordinal)).Append('\n')
                .Append(sql, tailEnd, sql.Length - tailEnd);
            return sb.ToString();
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    internal static bool IsGroupSubquery(string group)
    {
        return group.TrimStart().StartsWith("SELECT COALESCE(min(b0.\"Id\") FILTER (WHERE b0.\"PrimaryVersionId\" IS NULL), min(b0.\"Id\"))", StringComparison.Ordinal)
            && GroupEnd.IsMatch(group)
            && !OuterAlias.IsMatch(group)
            && !group.Contains("k__", StringComparison.Ordinal)
            && !group.Contains("g__", StringComparison.Ordinal);
    }

    /// <summary>Index of the ')' matching the '(' at <paramref name="open"/>, skipping quoted text; -1 if unbalanced.</summary>
    internal static int FindClose(string s, int open)
    {
        if (open < 0 || open >= s.Length || s[open] != '(')
        {
            return -1;
        }

        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\'' || c == '"')
            {
                var end = s.IndexOf(c, i + 1);
                while (end >= 0 && end + 1 < s.Length && s[end + 1] == c)
                {
                    end = s.IndexOf(c, end + 2);
                }

                if (end < 0)
                {
                    return -1;
                }

                i = end;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }
}
