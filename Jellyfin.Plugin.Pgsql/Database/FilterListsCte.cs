using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Moves the lists that Jellyfin's filters exclude (blocked tags, watched items) in front of the statement, each once.
/// </summary>
/// <remarks>
/// A user's filters arrive as <c>x NOT IN (SELECT ...)</c> and <c>COALESCE(x IN (SELECT ...), FALSE)</c>, repeated for every
/// level of folders, versions and collections: one statement can hold the same four lists six times. PostgreSQL hashes such a
/// list once, but prices building it into every lookup of the table it filters. Reading 3,000 episodes by key then looks dearer
/// than reading all 200k items, and the big scan is chosen again and again.
/// As <c>WITH l0__ AS MATERIALIZED</c> a list is priced once and shared by all its uses; the lookups look as cheap as they are,
/// and there is less to plan. These two forms are never turned into joins, so nothing else is lost. A list is moved only when it
/// mentions no alias from outside itself: its rows, and what <c>NOT IN</c> does with nulls among them, stay the same.
/// </remarks>
internal static class FilterListsCte
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex List = new(
        @"(?:""[A-Za-z0-9_]+"" NOT IN|COALESCE\([a-z][a-z0-9_]*\.""[A-Za-z0-9_]+"" IN|(?<or>\(| OR )[a-z][a-z0-9_]*\.""[A-Za-z0-9_]+"" IN|(?<v>b\d*\.""PrimaryVersionId"") IS NOT NULL AND \k<v> IN) \((?=\s*SELECT )",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex UsedAlias = new(
        @"(?<![A-Za-z0-9_""])([a-z_][a-z0-9_]*)\.""",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex DefinedAlias = new(
        @"(?:""|\)) AS ([a-z_][a-z0-9_]*)(?![A-Za-z0-9_""])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex Watched = new(
        @"FROM ""AncestorIds"" AS (?<a>a\d*)\s+WHERE \k<a>\.""ParentItemId"" = [a-z]\d*\.""[A-Za-z]+"" AND (?<item>EXISTS \(\s*SELECT 1\s+FROM ""BaseItems"" AS (?<b>b\d*)\s+WHERE )",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        Timeout);

    private static readonly Regex Blank = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled, Timeout);

    /// <summary>Takes the lists out of <paramref name="sql"/>; <paramref name="ctes"/> gets their definitions.</summary>
    /// <returns>The statement that reads the lists by name, or <c>null</c> when there is nothing to move.</returns>
    internal static string? Extract(string? sql, List<string> ctes)
    {
        if (sql is null || !sql.StartsWith("SELECT ", StringComparison.Ordinal) || !sql.Contains(" IN (", StringComparison.Ordinal) || sql.Contains("l0__", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            var found = new List<string>();
            var body = new StringBuilder(sql.Length);
            var from = 0;
            for (var m = List.Match(sql); m.Success; m = List.Match(sql, Math.Max(from, m.Index + m.Length)))
            {
                var open = m.Index + m.Length - 1;
                var close = GroupedListingRewrite.FindClose(sql, open);
                if (close < 0)
                {
                    return null;
                }

                var list = sql.Substring(open + 1, close - open - 1).Trim();
                var alternative = !m.Groups["or"].Success || m.Groups["or"].Value != "(" || sql.AsSpan(close + 1).TrimStart().StartsWith("OR ", StringComparison.Ordinal);
                if (!alternative || !StandsAlone(list))
                {
                    continue; // the lists inside it may still be movable
                }

                var key = Key(list);
                if (!names.TryGetValue(key, out var name))
                {
                    name = "l" + found.Count + "__";
                    names.Add(key, name);
                    found.Add(name + " (v) AS MATERIALIZED (\n" + list + "\n)");
                }

                body.Append(sql, from, open + 1 - from).Append("SELECT v FROM ").Append(name).Append(')');
                from = close + 1;
            }

            if (found.Count == 0)
            {
                return null;
            }

            var result = AskWatchedFirst(body.Append(sql, from, sql.Length - from).ToString(), found);
            ctes.AddRange(found);
            return result;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// "Does this folder hold a watched item?" opened every item below the folder (92k episodes) to compare it with the watched
    /// list. The item check says <c>b."Id" = a."ItemId"</c>, so the same comparison can be made on <c>a."ItemId"</c> first, from
    /// the index alone; only the watched ones are opened.
    /// </summary>
    private static string AskWatchedFirst(string sql, List<string> ctes)
    {
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        var body = new StringBuilder(sql.Length);
        var from = 0;
        foreach (Match m in Watched.Matches(sql))
        {
            var open = sql.IndexOf('(', m.Groups["item"].Index);
            var start = m.Groups["item"].Index + m.Groups["item"].Length;
            var close = GroupedListingRewrite.FindClose(sql, open);
            if (close < 0)
            {
                continue;
            }

            var item = m.Groups["b"].Value;
            var tail = new Regex(
                @" AND (?<or>\(" + item + @"\.""Id"" IN \(SELECT v FROM (?<p>l\d+__)\) OR " + item + @"\.""Id"" IN \(SELECT v FROM (?<v>l\d+__)\) OR \(" + item
                + @"\.""PrimaryVersionId"" IS NOT NULL AND " + item + @"\.""PrimaryVersionId"" IN \(SELECT v FROM (?<w>l\d+__)\)\)\)) AND " + item + @"\.""Id"" = " + m.Groups["a"].Value + @"\.""ItemId""\s*$",
                RegexOptions.CultureInvariant,
                Timeout).Match(sql[start..close]);
            if (!tail.Success || !Balanced(sql.AsSpan(start, tail.Index)))
            {
                // the same for "holds a partly watched item"
                var begun = new Regex(
                    @" AND EXISTS \(\s*SELECT 1\s+FROM ""UserData"" AS (?<u>u\d*)\s+WHERE " + item + @"\.""Id"" = \k<u>\.""ItemId"" AND (?<cond>\k<u>\.""UserId"" = [^\s()]+ AND \k<u>\.""PlaybackPositionTicks"" > [^\s()]+)\s*\) AND "
                    + item + @"\.""Id"" = " + m.Groups["a"].Value + @"\.""ItemId""\s*$",
                    RegexOptions.CultureInvariant,
                    Timeout).Match(sql[start..close]);
                if (!begun.Success || !Balanced(sql.AsSpan(start, begun.Index)))
                {
                    continue;
                }

                var u = begun.Groups["u"].Value;
                var key = begun.Groups["cond"].Value.Replace(u + ".", "x.", StringComparison.Ordinal);
                if (!versions.TryGetValue(key, out var list))
                {
                    list = "l" + ctes.Count + "__";
                    versions.Add(key, list);
                    ctes.Add(list + " (v) AS MATERIALIZED (\nSELECT x.\"ItemId\" FROM \"UserData\" AS x WHERE " + key + "\n)");
                }

                // COALESCE: a plain IN would become a join again
                body.Append(sql, from, m.Groups["item"].Index - from)
                    .Append("COALESCE(").Append(m.Groups["a"].Value).Append(".\"ItemId\" IN (SELECT v FROM ").Append(list).Append("), FALSE) AND ");
                from = m.Groups["item"].Index;
                continue;
            }

            var w = tail.Groups["w"].Value;
            if (!versions.TryGetValue(w, out var name))
            {
                name = "l" + ctes.Count + "__";
                versions.Add(w, name);
                ctes.Add(name + " (v) AS MATERIALIZED (\nSELECT x.\"Id\" FROM \"BaseItems\" AS x WHERE x.\"PrimaryVersionId\" IN (SELECT v FROM " + w + ")\n)");
            }

            var id = m.Groups["a"].Value + ".\"ItemId\" IN (SELECT v FROM ";
            body.Append(sql, from, m.Groups["item"].Index - from)
                .Append('(').Append(id).Append(tail.Groups["p"].Value).Append(") OR ").Append(id).Append(tail.Groups["v"].Value).Append(") OR ").Append(id).Append(name).Append(")) AND ");
            from = m.Groups["item"].Index;
        }

        return from == 0 ? sql : body.Append(sql, from, sql.Length - from).ToString();
    }

    private static bool Balanced(ReadOnlySpan<char> text)
    {
        var depth = 0;
        foreach (var c in text)
        {
            depth += c == '(' ? 1 : c == ')' ? -1 : 0;
            if (depth < 0)
            {
                return false;
            }
        }

        return depth == 0;
    }

    /// <summary>Whether every table alias the subquery uses is one it defines itself.</summary>
    internal static bool StandsAlone(string subquery)
    {
        var defined = Defined(subquery);
        foreach (Match m in UsedAlias.Matches(subquery))
        {
            if (!defined.Contains(m.Groups[1].Value))
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<string> Defined(string subquery)
    {
        var defined = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in DefinedAlias.Matches(subquery))
        {
            defined.Add(m.Groups[1].Value);
        }

        return defined;
    }

    /// <summary>The list with its aliases numbered by appearance and blanks evened out: equal keys are the same list.</summary>
    private static string Key(string list)
    {
        var defined = Defined(list);
        var order = new Dictionary<string, string>(StringComparer.Ordinal);
        string Name(string alias)
        {
            if (!order.TryGetValue(alias, out var n))
            {
                n = "~" + order.Count;
                order.Add(alias, n);
            }

            return n;
        }

        var s = UsedAlias.Replace(list, m => Name(m.Groups[1].Value) + ".\"");
        s = DefinedAlias.Replace(s, m => defined.Contains(m.Groups[1].Value) ? m.Value[..^m.Groups[1].Length] + Name(m.Groups[1].Value) : m.Value);
        return Blank.Replace(s, " ");
    }
}
