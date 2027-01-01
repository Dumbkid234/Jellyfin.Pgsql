using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Keeps Jellyfin's "does this folder hold a matching item?" checks as per-folder checks.
/// </summary>
/// <remarks>
/// To list the series with something unwatched (or in progress), Jellyfin 12.4 asks for each folder
/// <c>EXISTS (SELECT 1 FROM "AncestorIds" AS a WHERE a."ParentItemId" = b."Id" AND EXISTS (SELECT 1 FROM "BaseItems" AS b0
/// WHERE ... AND b0."Id" = a."ItemId"))</c>, and the same for the children of collections (<c>= l."ChildId"</c>).
/// PostgreSQL may answer that by first collecting every ancestor of every matching item (400k rows, ~0.3 s, twice with
/// collections) although only some hundred series are asked about and the first episode settles most of them.
/// <c>OFFSET 0</c> never changes the result of an <c>EXISTS</c>, but PostgreSQL doesn't turn such a subquery into a hashed
/// one, so it is asked per folder through <c>idx_ancestorids_parent_item</c> and stops at the first hit.
/// Only the two correlations above are touched; any parse doubt passes the text through unchanged.
/// </remarks>
internal static class DescendantCheckFence
{
    private const string Fence = " OFFSET 0";

    private static readonly Regex Check = new(
        @"EXISTS \((?=\s*SELECT 1\s+FROM ""AncestorIds"" AS (a\d*)\s+WHERE \1\.""ParentItemId"" = (?:b\d*\.""Id""|l\d*\.""ChildId"") AND EXISTS \()",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    /// <summary>The fenced SQL, or <c>null</c> when the text has no such check.</summary>
    internal static string? TryRewrite(string? sql)
    {
        if (sql is null || !sql.Contains("\"AncestorIds\" AS a", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var ends = new List<int>();
            for (var m = Check.Match(sql); m.Success; m = m.NextMatch())
            {
                var end = ClosingParenthesis(sql, m.Index + m.Length - 1);
                if (end < 0)
                {
                    return null;
                }

                if (!sql.AsSpan(0, end).TrimEnd().EndsWith("OFFSET 0", StringComparison.Ordinal))
                {
                    ends.Add(end);
                }
            }

            if (ends.Count == 0)
            {
                return null;
            }

            ends.Sort();
            var result = new StringBuilder(sql.Length + (ends.Count * Fence.Length));
            var from = 0;
            foreach (var end in ends)
            {
                result.Append(sql, from, end - from).Append(Fence);
                from = end;
            }

            return result.Append(sql, from, sql.Length - from).ToString();
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>The index of the parenthesis that closes the one at <paramref name="open"/>, string literals skipped; -1 if none.</summary>
    private static int ClosingParenthesis(string sql, int open)
    {
        var depth = 0;
        var literal = false;
        for (var i = open; i < sql.Length; i++)
        {
            var c = sql[i];
            if (c == '\'')
            {
                literal = !literal;
            }
            else if (!literal && c == '(')
            {
                depth++;
            }
            else if (!literal && c == ')' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }
}
