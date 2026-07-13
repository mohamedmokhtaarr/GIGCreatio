# OracleCdcReader

A .NET 10 console application that reads Oracle 19c redo logs using LogMiner and writes change events to structured daily text files.

## Monitored Tables

- `EXTERNALNSA.HK_CONTACT`
- `EXTERNALNSA.HK_CLAIMS`

Both tables reside in `CDB$ROOT` (CON_ID = 1).

## Prerequisites

- .NET 10 SDK
- Oracle 19c database (CDB mode)
- Oracle user with SYSDBA privilege

### Required Oracle Grants

Connect as SYSDBA and grant the following to the user that will run LogMiner:

```sql
GRANT LOGMINING TO sys;
GRANT SELECT ANY DICTIONARY TO sys;
GRANT EXECUTE ON DBMS_LOGMNR TO sys;
GRANT EXECUTE ON DBMS_LOGMNR_D TO sys;
```

> **Note:** When connecting as `SYS` with `DBA Privilege=SYSDBA`, these grants are typically already in place. If you use a different user, apply the grants to that user.

### Supplemental Logging

LogMiner requires supplemental logging to be enabled. Run as SYSDBA:

```sql
ALTER DATABASE ADD SUPPLEMENTAL LOG DATA;
ALTER DATABASE ADD SUPPLEMENTAL LOG DATA (ALL) COLUMNS;
```

## Configuration

Edit `appsettings.json` before running:

```json
{
  "Oracle": {
    "ConnectionString": "User Id=sys;Password=YourPassword;Data Source=localhost:1521/ORCL;DBA Privilege=SYSDBA;"
  },
  "Output": {
    "Directory": "C:/CdcOutput"
  },
  "Polling": {
    "IntervalSeconds": 3
  }
}
```

## Build and Run

```bash
cd OracleCdcReader
dotnet build
dotnet run
```

The application will:

1. Connect to Oracle as SYSDBA
2. On first run, read the current SCN and save it to `checkpoint.txt`
3. Poll every 3 seconds for new changes in the redo logs
4. Write change events to `cdc_changes_YYYYMMDD.txt` in the output directory
5. Print a summary line to the console for each captured event

Press `Ctrl+C` to shut down gracefully.

## Output

### Change Event File (`cdc_changes_YYYYMMDD.txt`)

```
=====================================
Timestamp : 2024-01-15 14:23:01
Operation : UPDATE
Table     : EXTERNALNSA.HK_CLAIMS
SCN       : 1234567
TxnId     : 01002300
SQL_REDO  : update "EXTERNALNSA"."HK_CLAIMS" set "STATUS" = 'CLOSED' where ...
SQL_UNDO  : update "EXTERNALNSA"."HK_CLAIMS" set "STATUS" = 'OPEN' where ...
=====================================
```

### Console Output

```
[14:23:01] UPDATE on HK_CLAIMS | SCN: 1234567
```

### Error Log (`errors_YYYYMMDD.txt`)

Recoverable errors (ORA-01284, ORA-00942) are logged here and the application continues polling.

## Checkpoint

The file `checkpoint.txt` (in the application directory) stores the last processed SCN. Delete this file to re-initialize from the current SCN on next startup.
