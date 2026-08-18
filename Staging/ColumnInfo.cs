namespace RcsDtMigration.Staging;

/// <summary>Metadata for one destination table column, read from INFORMATION_SCHEMA.COLUMNS.</summary>
public class ColumnInfo
{
    public required string Name { get; set; }
    public required string DataType { get; set; }
    public int? MaxLength { get; set; }
    public bool Nullable { get; set; }
}
