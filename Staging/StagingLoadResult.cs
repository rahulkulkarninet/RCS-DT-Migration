namespace RcsDtMigration.Staging;

/// <summary>Result of streaming a table's CSV files into staging. Return shape of load_staging_file_group.</summary>
public class StagingLoadResult
{
    public bool Success { get; set; }
    public int RowsRead { get; set; }
    public int RowsInserted { get; set; }
    public int Chunks { get; set; }
    public double DurationSeconds { get; set; }
    public Dictionary<string, double> FinancialSummary { get; set; } = new();
    public string ErrorMessage { get; set; } = "";
}
