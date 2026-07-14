namespace OracleCdcReader.Configuration;

public sealed class SyncSettings
{
    public const string SectionName = "Sync";

    public bool Enabled { get; set; } = true;

    public string SchemaName { get; set; } = "Contact";

    public string OracleMatchColumn { get; set; } = "ASR_ID";

    public string CreatioMatchField { get; set; } = "UsrASR_ID";

    public Dictionary<string, string> FieldMap { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ASR_ID"] = "UsrASR_ID",
        ["ASR_FST_NAME"] = "UsrINSURED_FST_NAME",
        ["ASR_FAM_NAME"] = "UsrINSURED_FAM_NAME"
    };
}
