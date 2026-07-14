using System.Text;
using OracleCdcReader.Models;

namespace OracleCdcReader.Services;

// Extracts column-level values from the SQL statements LogMiner emits in SQL_REDO / SQL_UNDO.
// LogMiner statements are single, well-formed DML with double-quoted identifiers and single-quoted
// literals, e.g.:
//   insert into "EXTERNALNSA"."HK_CONTACT"("ID","NAME") values ('1','Jane');
//   update "EXTERNALNSA"."HK_CONTACT" set "NAME" = 'Jane' where "ID" = '1' and "NAME" = 'John';
//   delete from "EXTERNALNSA"."HK_CONTACT" where "ID" = '1';
// This is a pragmatic parser for those shapes — not a general SQL engine. Non-string values
// (numbers, NULL, TO_DATE(...), HEXTORAW(...), etc.) are preserved verbatim.
public static class LogMinerSqlParser
{
    private static readonly IReadOnlyList<string> NoColumns = Array.Empty<string>();
    private static readonly IReadOnlyDictionary<string, string?> NoValues =
        new Dictionary<string, string?>(0);

    public static ParsedChange Parse(string operation, string sqlRedo, string sqlUndo)
    {
        switch ((operation ?? string.Empty).Trim().ToUpperInvariant())
        {
            case "INSERT":
            {
                var values = ParseInsert(sqlRedo, sqlUndo);
                return new ParsedChange(values.Keys.ToArray(), values, NoValues, NoValues);
            }
            case "UPDATE":
            {
                var newValues = ParseSetClause(sqlRedo);   // SQL_REDO SET   => new values of changed columns
                var oldValues = ParseSetClause(sqlUndo);   // SQL_UNDO SET   => previous values of changed columns
                var rowImage  = ParseWhereClause(sqlRedo); // SQL_REDO WHERE => old value of every logged column

                // Any column present in the WHERE row-image but NOT in the SET clause kept its value.
                // (This is only complete when ALL COLUMNS supplemental logging is enabled on the table;
                //  otherwise the WHERE clause carries just the key/identifying columns.)
                var unchanged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in rowImage)
                    if (!newValues.ContainsKey(kvp.Key))
                        unchanged[kvp.Key] = kvp.Value;

                return new ParsedChange(newValues.Keys.ToArray(), newValues, oldValues, unchanged);
            }
            case "DELETE":
            {
                // SQL_UNDO for a delete is an INSERT that reconstructs the removed row.
                var oldValues = ParseInsert(sqlUndo, null);
                return new ParsedChange(NoColumns, NoValues, oldValues, NoValues);
            }
            default:
                return new ParsedChange(NoColumns, NoValues, NoValues, NoValues);
        }
    }

    // Parses `insert into <table>(cols) values (vals)` into column -> value.
    // When LogMiner omits the column list, falls back to the row image in SQL_UNDO
    // (for INSERT, undo is typically `delete ... where col = val and ...`).
    private static Dictionary<string, string?> ParseInsert(string sql, string? sqlUndo)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(sql))
        {
            return TryInsertFallback(sqlUndo, result);
        }

        var (colOpen, colClose) = FindParenGroup(sql, 0);
        if (colOpen < 0)
        {
            return TryInsertFallback(sqlUndo, result);
        }

        // Start after the column-list ')' — starting ON that ')' decrements depth below zero
        // and prevents FindTopLevel from locating the VALUES keyword.
        int valuesPos = FindTopLevel(sql, "values", colClose + 1);
        if (valuesPos < 0)
        {
            return TryInsertFallback(sqlUndo, result);
        }

        var (valOpen, valClose) = FindParenGroup(sql, valuesPos);
        if (valOpen < 0)
        {
            return TryInsertFallback(sqlUndo, result);
        }

        var columns = SplitTopLevel(sql.Substring(colOpen + 1, colClose - colOpen - 1), ',');
        var values = SplitTopLevel(sql.Substring(valOpen + 1, valClose - valOpen - 1), ',');

        for (int i = 0; i < columns.Count; i++)
        {
            string col = CleanIdentifier(columns[i]);
            if (col.Length == 0) continue;
            result[col] = i < values.Count ? CleanValue(values[i]) : null;
        }

        return result.Count > 0 ? result : TryInsertFallback(sqlUndo, result);
    }

    private static Dictionary<string, string?> TryInsertFallback(
        string? sqlUndo,
        Dictionary<string, string?> result)
    {
        if (string.IsNullOrWhiteSpace(sqlUndo))
        {
            return result;
        }

        // INSERT undo is a DELETE with the full row in its WHERE clause.
        var fromWhere = ParseWhereClause(sqlUndo);
        foreach (var kvp in fromWhere)
        {
            result[kvp.Key] = kvp.Value;
        }

        return result;
    }

    // Parses the `set "C1" = v1, "C2" = v2` portion of an update into column -> value.
    private static Dictionary<string, string?> ParseSetClause(string sql)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(sql)) return result;

        int setPos = FindTopLevel(sql, " set ", 0);
        if (setPos < 0) return result;
        int start = setPos + " set ".Length;

        int wherePos = FindTopLevel(sql, " where ", start);
        int end = wherePos < 0 ? sql.Length : wherePos;

        string setClause = sql.Substring(start, end - start);
        foreach (var assignment in SplitTopLevel(setClause, ','))
        {
            int eq = IndexOfTopLevelChar(assignment, '=');
            if (eq < 0) continue;
            string col = CleanIdentifier(assignment.Substring(0, eq));
            if (col.Length == 0) continue;
            result[col] = CleanValue(assignment.Substring(eq + 1));
        }
        return result;
    }

    // Parses the `where "C1" = v1 and "C2" is null and ...` portion of an update/delete into column -> value.
    // Each column here carries its pre-change value; with ALL COLUMNS supplemental logging this covers the
    // entire row, giving us the unchanged columns.
    private static Dictionary<string, string?> ParseWhereClause(string sql)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(sql)) return result;

        int wherePos = FindTopLevel(sql, " where ", 0);
        if (wherePos < 0) return result;
        int start = wherePos + " where ".Length;

        string whereClause = sql.Substring(start).TrimEnd().TrimEnd(';');
        foreach (var predicate in SplitTopLevelToken(whereClause, "and"))
        {
            string p = predicate.Trim();
            if (p.Length == 0) continue;

            // "COL" IS NULL
            int isNull = FindTopLevel(p, " is null", 0);
            if (isNull >= 0)
            {
                string nullCol = CleanIdentifier(p.Substring(0, isNull));
                if (nullCol.Length > 0) result[nullCol] = null;
                continue;
            }

            // "COL" = value
            int eq = IndexOfTopLevelChar(p, '=');
            if (eq < 0) continue;
            string col = CleanIdentifier(p.Substring(0, eq));
            if (col.Length > 0) result[col] = CleanValue(p.Substring(eq + 1));
        }
        return result;
    }

    // ---- low-level helpers: all respect single-quoted strings ('' = escaped quote) and parens ----

    // Splits on `sep` only at paren depth 0 and outside string literals.
    private static List<string> SplitTopLevel(string s, char sep)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        bool inStr = false;
        int depth = 0;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                sb.Append(c);
                if (c == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'') sb.Append(s[++i]); // escaped ''
                    else inStr = false;
                }
                continue;
            }

            switch (c)
            {
                case '\'': inStr = true; sb.Append(c); break;
                case '(': depth++; sb.Append(c); break;
                case ')': depth--; sb.Append(c); break;
                default:
                    if (c == sep && depth == 0) { parts.Add(sb.ToString()); sb.Clear(); }
                    else sb.Append(c);
                    break;
            }
        }
        if (sb.Length > 0) parts.Add(sb.ToString());
        return parts;
    }

    // Splits on a whole-word keyword (e.g. "and") at paren depth 0 and outside string literals.
    // The keyword must be bounded by whitespace so it won't match inside identifiers or values.
    private static List<string> SplitTopLevelToken(string s, string token)
    {
        var parts = new List<string>();
        bool inStr = false;
        int depth = 0, segStart = 0;

        for (int i = 0; i <= s.Length - token.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'') i++;
                    else inStr = false;
                }
                continue;
            }
            if (c == '\'') { inStr = true; continue; }
            if (c == '(') { depth++; continue; }
            if (c == ')') { depth--; continue; }

            if (depth == 0
                && (i == 0 || char.IsWhiteSpace(s[i - 1]))
                && string.Compare(s, i, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) == 0
                && (i + token.Length >= s.Length || char.IsWhiteSpace(s[i + token.Length])))
            {
                parts.Add(s.Substring(segStart, i - segStart));
                i += token.Length;
                segStart = i;
            }
        }
        parts.Add(s.Substring(segStart));
        return parts;
    }

    private static int IndexOfTopLevelChar(string s, char target)
    {
        bool inStr = false;
        int depth = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'') i++;
                    else inStr = false;
                }
                continue;
            }
            if (c == '\'') inStr = true;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == target && depth == 0) return i;
        }
        return -1;
    }

    // Case-insensitive search for `token` at paren depth 0 and outside string literals.
    private static int FindTopLevel(string s, string token, int start)
    {
        bool inStr = false;
        int depth = 0;
        for (int i = start; i <= s.Length - token.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'') i++;
                    else inStr = false;
                }
                continue;
            }
            if (c == '\'') { inStr = true; continue; }
            if (c == '(') { depth++; continue; }
            if (c == ')') { depth--; continue; }
            if (depth == 0 && string.Compare(s, i, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) == 0)
                return i;
        }
        return -1;
    }

    // Finds the first balanced ( ... ) group at or after `start`, returning its open/close indices.
    private static (int open, int close) FindParenGroup(string s, int start)
    {
        int open = -1, depth = 0;
        bool inStr = false;
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'') i++;
                    else inStr = false;
                }
                continue;
            }
            if (c == '\'') inStr = true;
            else if (c == '(') { if (open < 0) open = i; depth++; }
            else if (c == ')') { depth--; if (depth == 0) return (open, i); }
        }
        return (-1, -1);
    }

    private static string CleanIdentifier(string raw) => raw.Trim().Trim('"').Trim();

    // Normalizes a LogMiner value token: NULL -> null, simple 'text' literals unquoted/unescaped,
    // everything else (numbers, function calls like TO_DATE(...)) kept verbatim.
    private static string? CleanValue(string raw)
    {
        string v = raw.Trim().TrimEnd(';').Trim();
        if (v.Length == 0) return string.Empty;
        if (v.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return null;

        if (v.Length >= 2 && v[0] == '\'' && v[^1] == '\'')
            return v.Substring(1, v.Length - 2).Replace("''", "'");

        return v;
    }
}
