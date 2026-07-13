namespace OracleCdcReader.Models;

public sealed record CdcChangeEvent(
    long Scn,
    DateTime Timestamp,
    string Operation,
    string TableName,
    string SqlRedo,
    string SqlUndo,
    string TransactionId);
