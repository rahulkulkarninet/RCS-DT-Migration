namespace RcsDtMigration.SqlMigration;

/// <summary>Result of executing one SQL file. Return shape of _execute_with_pyodbc / _execute_with_sqlcmd.</summary>
public class SqlExecutionResult
{
    public int? ExecutionOrder { get; set; }
    public int Sequence { get; set; }
    public required string TableName { get; set; }
    public string? Subfolder { get; set; }
    public string? FilePath { get; set; }
    public required string Method { get; set; }
    public bool Executed { get; set; }
    public long RowsAffected { get; set; }
    public double ExecutionTimeSeconds { get; set; }
    public DateTime? StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public double RowsPerSecond { get; set; }
    public string? Error { get; set; }
    public bool DryRun { get; set; }
    public string? SqlPreview { get; set; }
    public string TransactionMode { get; set; } = "";
    public bool? TransactionCommitted { get; set; }
    public bool? Skipped { get; set; }
    public bool? Resumed { get; set; }
}
