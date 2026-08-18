namespace RcsDtMigration.Models;

public class StatusUpdateResult
{
    public bool Success { get; set; }
    public string? MappingFile { get; set; }
    public int? TotalCodesLoaded { get; set; }
    public int? DuplicateCodesSkipped { get; set; }
    public int? ResolvedStatuses { get; set; }
    public int? RowsUpdated { get; set; }
    public List<string>? InvalidStatuses { get; set; }
    public string? StatusMessage { get; set; }
    public string? Error { get; set; }
}

public class StatusCheckResult
{
    public required string StatusMessage { get; set; }
    public required List<string> InvalidStatuses { get; set; }
}

public class MethodBreakdown
{
    public int Files { get; set; }
    public int Success { get; set; }
    public int Failed { get; set; }
}

public class MixedExecutionMethodBreakdown
{
    public required MethodBreakdown Pyodbc { get; set; }
    public required MethodBreakdown Sqlcmd { get; set; }
}

public class MixedExecutionResult
{
    public Dictionary<string, Dictionary<string, object?>>? ExecutionResults { get; set; }
    public int? PyodbcExecuted { get; set; }
    public int? SqlcmdExecuted { get; set; }
    public double? TotalExecutionTime { get; set; }
    public MixedExecutionMethodBreakdown? MethodBreakdown { get; set; }
    public string? Error { get; set; }
}
