using System.Data;
using Microsoft.Extensions.Logging;
using RcsDtMigration.Models;
using RcsDtMigration.SqlMigration;

namespace RcsDtMigration.Orchestration;

public class CustomerGroup
{
    public string? Db { get; set; }
    public List<string> Files { get; set; } = new();
}

public class FileValidationResult
{
    public List<string> ValidFiles { get; set; } = new();
    public List<string> InvalidFiles { get; set; } = new();
    public List<string> ValidTables { get; set; } = new();
    public List<string> InvalidTables { get; set; } = new();
    public long TotalExpectedRows { get; set; }
}

public class CustomerSetupResult
{
    public required string CustomerCode { get; set; }
    public required string Db { get; set; }
    public string? StagingLoadId { get; set; }
    public int? EntityId { get; set; }
    public string? LoadId { get; set; }
    public int? SessionId { get; set; }
    public string? User { get; set; }
    public bool SetupSuccess { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Holds one customer's setup output (LoadID/SessionID/EntityID/paths/logger) across the
/// gap between the upfront setup-all-customers pass and that customer's later staging+migration
/// pass, once staging tables are no longer truncated between customers.
/// </summary>
public class CustomerBatchContext
{
    public required string CustomerCode { get; set; }
    public required string Db { get; set; }
    public required List<string> Files { get; set; }
    public required CustomerSetupResult SetupResult { get; set; }
    public Dictionary<string, string>? CustomerPaths { get; set; }
    public ILogger? CustomerLogger { get; set; }
}

public class TableStagingResult
{
    public long RowsProcessed { get; set; }
    public long RowsInserted { get; set; }
    public bool InsertSuccess { get; set; }
    public int Status { get; set; }
}

/// <summary>One row destined for RC_Processing_Stats. Fixed columns plus a config-driven set of financial columns.</summary>
public class ProcessingStatRow
{
    public string? RunId { get; set; }
    public string? StagingLoadId { get; set; }
    public required string CustomerCode { get; set; }
    public required string Db { get; set; }
    public int? EntityId { get; set; }
    public string? User { get; set; }
    public string? FromTable { get; set; }
    public required string TableName { get; set; }
    public int FilesCount { get; set; }
    public long CsvRows { get; set; }
    public long RowsInserted { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public double DurationSeconds { get; set; }
    public double RowsPerSecond { get; set; }
    public bool Success { get; set; }
    public string ErrorMessage { get; set; } = "";
    public string? MigrationLoadId { get; set; }
    public int? MigrationSessionId { get; set; }
    public Dictionary<string, double?> FinancialValues { get; set; } = new();
}

public static class ProcessingStatsTableBuilder
{
    /// <summary>Build a DataTable ready for DatabaseHelper.BulkInsertFrame(..., "RC_Processing_Stats").</summary>
    public static DataTable Build(IEnumerable<ProcessingStatRow> rows, List<string> financialColumns)
    {
        var table = new DataTable();
        table.Columns.Add("RunID", typeof(string));
        table.Columns.Add("Staging_LoadID", typeof(string));
        table.Columns.Add("customer_code", typeof(string));
        table.Columns.Add("db", typeof(string));
        table.Columns.Add("EntityID", typeof(int));
        table.Columns.Add("user", typeof(string));
        table.Columns.Add("from_table", typeof(string));
        table.Columns.Add("table_name", typeof(string));
        table.Columns.Add("files_count", typeof(int));
        table.Columns.Add("csv_rows", typeof(long));
        table.Columns.Add("rows_inserted", typeof(long));
        table.Columns.Add("start_time", typeof(DateTime));
        table.Columns.Add("end_time", typeof(DateTime));
        table.Columns.Add("duration_seconds", typeof(double));
        table.Columns.Add("rows_per_second", typeof(double));
        table.Columns.Add("success", typeof(bool));
        table.Columns.Add("error_message", typeof(string));
        table.Columns.Add("Migration_LoadID", typeof(string));
        table.Columns.Add("Migration_SessionID", typeof(int));
        foreach (var col in financialColumns)
        {
            if (!table.Columns.Contains(col)) table.Columns.Add(col, typeof(double));
        }

        foreach (var r in rows)
        {
            var row = table.NewRow();
            row["RunID"] = (object?)r.RunId ?? DBNull.Value;
            row["Staging_LoadID"] = (object?)r.StagingLoadId ?? DBNull.Value;
            row["customer_code"] = r.CustomerCode;
            row["db"] = r.Db;
            row["EntityID"] = (object?)r.EntityId ?? DBNull.Value;
            row["user"] = (object?)r.User ?? DBNull.Value;
            row["from_table"] = (object?)r.FromTable ?? DBNull.Value;
            row["table_name"] = r.TableName;
            row["files_count"] = r.FilesCount;
            row["csv_rows"] = r.CsvRows;
            row["rows_inserted"] = r.RowsInserted;
            row["start_time"] = r.StartTime;
            row["end_time"] = r.EndTime;
            row["duration_seconds"] = r.DurationSeconds;
            row["rows_per_second"] = r.RowsPerSecond;
            row["success"] = r.Success;
            row["error_message"] = r.ErrorMessage;
            row["Migration_LoadID"] = (object?)r.MigrationLoadId ?? DBNull.Value;
            row["Migration_SessionID"] = (object?)r.MigrationSessionId ?? DBNull.Value;
            foreach (var col in financialColumns)
            {
                row[col] = r.FinancialValues.TryGetValue(col, out var v) && v.HasValue ? v.Value : DBNull.Value;
            }
            table.Rows.Add(row);
        }
        return table;
    }
}

/// <summary>
/// Combined result of processing one customer through staging and SQL migration.
/// Python built this by dict-merging two separately-returned dicts
/// ({**staging_result, **migration_result}); here CustomerLifecycleService copies
/// fields from each phase's result onto one instance instead.
/// </summary>
public class CustomerMigrationResult
{
    public required string CustomerCode { get; set; }
    public required string Db { get; set; }
    public int? EntityId { get; set; }
    public string? LoadId { get; set; }
    public int? SessionId { get; set; }
    public string? StagingLoadId { get; set; }

    // -- staging phase --
    public Dictionary<string, TableStagingResult> TablesProcessed { get; set; } = new();
    public long TotalRowsProcessed { get; set; }
    public long TotalRowsInserted { get; set; }
    public bool ProcessingSuccess { get; set; }
    public int TablesWithData { get; set; }
    public int EmptyTables { get; set; }
    public Dictionary<string, string>? CustomerPaths { get; set; }
    public List<ProcessingStatRow> ProcessingStats { get; set; } = new();
    public bool ValidationFailed { get; set; }
    public string? StagingStatus { get; set; }
    public FileValidationResult? ValidationDetails { get; set; }

    // -- SQL phase --
    public bool SqlMigrationCompleted { get; set; }
    public string? SqlMigrationError { get; set; }
    public MixedExecutionResult? SqlExecutionResults { get; set; }
    public int SqlFilesExecuted { get; set; }
    public int SqlFilesFailed { get; set; }
    public long SqlTotalRowsAffected { get; set; }
    public MigrationMetricsResult? MigrationStats { get; set; }
    public List<ProcessingStatRow> MigrationProcessingStats { get; set; } = new();
    public string? SqlExportPath { get; set; }
    public string ExecutionMethod { get; set; } = "";
    public StatusUpdateResult? MaStatusUpdate { get; set; }
    public StatusCheckResult? StatusCheck { get; set; }

    // -- lifecycle / summary --
    public string OverallStatus { get; set; } = "";
    public bool SetupFailed { get; set; }
    public string? Error { get; set; }
}
