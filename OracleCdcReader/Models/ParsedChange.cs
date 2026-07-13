namespace OracleCdcReader.Models;

// Structured, column-level view of a change, extracted from the LogMiner SQL_REDO/SQL_UNDO text.
//   INSERT: NewValues = inserted row; OldValues/UnchangedValues empty; ChangedColumns = every inserted column.
//   UPDATE: NewValues = new values of changed columns; OldValues = their previous values;
//           ChangedColumns = exactly the columns that were modified;
//           UnchangedValues = columns that kept their value (requires ALL COLUMNS supplemental logging;
//           without it, only key/identifying columns appear here).
//   DELETE: OldValues = the full row that was removed; NewValues/UnchangedValues empty; ChangedColumns empty.
// A value of null means the column was SQL NULL.
public sealed record ParsedChange(
    IReadOnlyList<string> ChangedColumns,
    IReadOnlyDictionary<string, string?> NewValues,
    IReadOnlyDictionary<string, string?> OldValues,
    IReadOnlyDictionary<string, string?> UnchangedValues);
