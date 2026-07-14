# OracleCdcReader + Creatio Members Sync

Watches Oracle `GIG_MEMBERS_AB` via LogMiner and syncs changes to Creatio **Members** (Contact object) at `http://10.0.20.135:83/`.

## Field mapping

| Oracle (`GIG_MEMBERS_AB`) | Creatio UI label | Creatio API field (`Contact`) |
|---|---|---|
| `ASR_ID` | ASR_ID | `UsrASR_ID` |
| `ASR_FST_NAME` | INSURED_FST_NAME | `UsrINSURED_FST_NAME` |
| `ASR_FAM_NAME` | INSURED_FAM_NAME | `UsrINSURED_FAM_NAME` |

The Members section in Creatio is a Freestyle app data model backed by the **Contact** schema.

## Run

```powershell
cd D:\Asset\Projects\gigcreatio\OracleCdcReader
dotnet run
```

When you run this SQL in Oracle:

```sql
update gig_members_ab
set asr_fst_name = 'Abdullah.'
where asr_id = '1007005141';
commit;
```

the app will detect the change within ~3 seconds and update the matching Creatio member.

## Configuration (`appsettings.json`)

- `Creatio:BaseUrl` — `http://10.0.20.135:83`
- `Sync:SchemaName` — Creatio object code (default: `Contact`)
- `Sync:CreatioMatchField` — `UsrASR_ID`
- `Sync:FieldMap` — Oracle column to Creatio field mapping

## Prerequisites on Creatio

The Members UI uses the **Contact** object with custom columns:

- `UsrASR_ID`
- `UsrINSURED_FST_NAME`
- `UsrINSURED_FAM_NAME`
