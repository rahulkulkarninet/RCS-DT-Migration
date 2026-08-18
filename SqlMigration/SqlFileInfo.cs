namespace RcsDtMigration.SqlMigration;

/// <summary>
/// Describes one migration SQL file as it moves through scan -> prepare -> export -> re-scan.
/// Python represented this as an evolving dict merged with new keys at each stage
/// ({**file_info, 'processed_content': ...}); this class carries every field that
/// accumulates across those stages instead of using a separate type per stage.
/// </summary>
public class SqlFileInfo
{
    public required int Sequence { get; set; }
    public required string TableName { get; set; }
    public required string Subfolder { get; set; }
    public required string Filename { get; set; }
    /// <summary>Source file path during scan; export folder path after ScanExportedSqlFiles.</summary>
    public required string Path { get; set; }
    /// <summary>Raw file content during scan; extracted SQL content after ScanExportedSqlFiles.</summary>
    public string Content { get; set; } = "";
    public List<string> VariablesFound { get; set; } = new();

    // -- Loop-variant fields (sequences 6-8: one file generated per metafield variable) --
    public string? MetafieldVariant { get; set; }
    public object? MetafieldValue { get; set; }
    public string? OriginalTableName { get; set; }

    // -- Metavalue_AccountSpecifics fields --
    public string? MetafieldMatched { get; set; }

    // -- Populated by PrepareSqlForExecution --
    public string? ProcessedContent { get; set; }
    public int VariablesReplaced { get; set; }
    public int VariablesRemaining { get; set; }
    public bool ReadyForExecution { get; set; }
    public string? PrepareError { get; set; }

    // -- Populated by ScanExportedSqlFiles --
    public string? OriginalFilename { get; set; }
}
