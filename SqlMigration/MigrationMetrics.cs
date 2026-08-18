namespace RcsDtMigration.SqlMigration;

/// <summary>Post-migration metrics for one destination table. Ported from the dict shape built in collect_migration_metrics.</summary>
public class TableMigrationMetrics
{
    public required string TableName { get; set; }
    public string? FromTable { get; set; }
    public long RowsInserted { get; set; }
    public double TotalDebt { get; set; }
    public double TotalCosts { get; set; }
    public double TotalPaid { get; set; }
    public double TotalOverpayments { get; set; }
    public double TotalOutstanding { get; set; }
    public double TotalCommission { get; set; }
    public double TotalInterest { get; set; }
    public bool QuerySuccessful { get; set; } = true;
    public bool Success { get; set; } = true;
    public string? ErrorMessage { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }

    /// <summary>Set the named result column (rows_inserted, total_debt, ...) by its JSON metric name.</summary>
    public void SetResultColumn(string resultColumn, double numericValue)
    {
        switch (resultColumn)
        {
            case "rows_inserted": RowsInserted = (long)numericValue; break;
            case "total_debt": TotalDebt = numericValue; break;
            case "total_costs": TotalCosts = numericValue; break;
            case "total_paid": TotalPaid = numericValue; break;
            case "total_overpayments": TotalOverpayments = numericValue; break;
            case "total_outstanding": TotalOutstanding = numericValue; break;
            case "total_commission": TotalCommission = numericValue; break;
            case "total_interest": TotalInterest = numericValue; break;
        }
    }

    /// <summary>Get the named result column (rows_inserted, total_debt, ...) by its JSON metric name.</summary>
    public double? GetResultColumn(string resultColumn) => resultColumn switch
    {
        "rows_inserted" => RowsInserted,
        "total_debt" => TotalDebt,
        "total_costs" => TotalCosts,
        "total_paid" => TotalPaid,
        "total_overpayments" => TotalOverpayments,
        "total_outstanding" => TotalOutstanding,
        "total_commission" => TotalCommission,
        "total_interest" => TotalInterest,
        _ => null,
    };
}

public class MigrationMetricsSummary
{
    public long TotalRecordsMigrated { get; set; }
    public int SuccessfulQueries { get; set; }
    public int FailedQueries { get; set; }
    public int TablesProcessed { get; set; }
}

public class MigrationMetricsResult
{
    public Dictionary<string, TableMigrationMetrics> Tables { get; set; } = new();
    public MigrationMetricsSummary Summary { get; set; } = new();
}

/// <summary>An individual metric's query configuration, expanded from a table's base_config + one metrics[] entry.</summary>
public class ExpandedMetricConfig
{
    public required string Table { get; set; }
    public string FilterBy { get; set; } = "loadid";
    public string? FromTable { get; set; }
    public required string Function { get; set; }
    public required string Column { get; set; }
    public string? Description { get; set; }
    public required string ResultColumn { get; set; }
}

/// <summary>Result of exporting prepared SQL files to a single execution folder. Return shape of export_prepared_sql.</summary>
public class SqlExportResult
{
    public List<string> ExportedFiles { get; set; } = new();
    public string? MasterFile { get; set; }
    public List<string> ExportErrors { get; set; } = new();
    public int TotalExported { get; set; }
    public bool ExportSuccess { get; set; }
}

/// <summary>Standardized error result for a customer's migration run. Ported from _create_error_result.</summary>
public class CustomerProcessingErrorResult
{
    public string? CustomerCode { get; set; }
    public int? EntityId { get; set; }
    public bool ValidationFailed { get; set; }
    public Dictionary<string, object?> TablesProcessed { get; set; } = new();
    public long TotalRowsProcessed { get; set; }
    public long TotalRowsInserted { get; set; }
    public bool ProcessingSuccess { get; set; }
    public bool SqlMigrationCompleted { get; set; }
    public required string Error { get; set; }
}
