namespace PgNimbus.Core;

/// <summary>
/// Marks the SQL pgNimbus sends on its own behalf (catalog reads for the schema
/// tree and completion, monitoring, permissions) so it can be told apart from
/// what a user ran. pg_stat_statements keeps the comments inside a statement in
/// the text it stores, so the slow-query shortlist can leave these out: before
/// the mark, the first rows a user saw there were the app's own completion-catalog
/// reads (found in the 0.14.0 release pass).
///
/// The mark goes after the statement's first word (<c>SELECT /* pgNimbus */ …</c>),
/// not in front of it. PostgreSQL 19's pg_stat_statements stores the statement from
/// its first token, so a leading comment is gone from the text it keeps (measured on
/// 19.0, extension 1.13), and the app's reads showed up in the list again. A comment
/// after the first word is kept by every version.
///
/// Only SQL the user did not write or ask for gets it. Their queries, browse
/// pages, EXPLAINs, imports and schema actions are theirs and stay unmarked.
/// </summary>
public static class InternalSql
{
    /// <summary>The comment every internal statement carries after its first word.</summary>
    public const string Marker = "/* pgNimbus */";

    /// <summary>
    /// Puts <see cref="Marker"/> after <paramref name="sql"/>'s first word, or in
    /// front of it when the text doesn't start with a word.
    /// </summary>
    public static string Tag(string sql)
    {
        var start = 0;
        while (start < sql.Length && char.IsWhiteSpace(sql[start]))
        {
            start++;
        }

        var end = start;
        while (end < sql.Length && char.IsAsciiLetter(sql[end]))
        {
            end++;
        }

        if (end == start || (end < sql.Length && !char.IsWhiteSpace(sql[end]) && sql[end] != '('))
        {
            return Marker + " " + sql;
        }

        return sql[..end] + " " + Marker + " " + sql[end..].TrimStart();
    }

    /// <summary>
    /// True when <paramref name="text"/> (as pg_stat_statements stored it) is one of
    /// ours: the marker right after the first word, or in front of it (how earlier
    /// versions tagged, still in the view on servers before 19).
    /// </summary>
    public static bool IsTagged(string text)
    {
        var span = text.AsSpan().TrimStart();
        if (span.StartsWith(Marker, StringComparison.Ordinal))
        {
            return true;
        }

        var word = 0;
        while (word < span.Length && char.IsAsciiLetter(span[word]))
        {
            word++;
        }

        return word > 0 && word < span.Length && char.IsWhiteSpace(span[word])
            && span[word..].TrimStart().StartsWith(Marker, StringComparison.Ordinal);
    }
}
