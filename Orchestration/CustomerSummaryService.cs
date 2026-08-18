using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Orchestration;

/// <summary>Encapsulates customer completion summary rendering and status derivation. Ported from services/workflows/customer_summary_service.py.</summary>
public class CustomerSummaryService
{
    public string PrintCustomerCompletionSummary(
        string customerCode, string db, CustomerMigrationResult result, ILogger customerLogger,
        int? entityId, string? currentLoadId, int? currentSessionId, string? stagingLoadId)
    {
        var stagingRows = result.TotalRowsInserted;
        var sqlFilesExecuted = result.SqlFilesExecuted;
        var sqlFilesFailed = result.SqlFilesFailed;
        var tablesProcessed = result.ProcessingStats.Count;
        var sqlMigrationCompleted = result.SqlMigrationCompleted;

        var migrationStats = result.MigrationStats;
        var migrationRows = migrationStats?.Tables.Values.Sum(m => m.RowsInserted) ?? 0;

        string migrationStatus, overallStatus;
        if (stagingRows > 0 && migrationRows == 0 && sqlMigrationCompleted)
        {
            migrationStatus = "MIGRATION FAILED - NO ROWS MIGRATED";
            overallStatus = "FAILED";
        }
        else if (stagingRows == 0 && sqlMigrationCompleted)
        {
            migrationStatus = "SUCCESS - NO DATA TO MIGRATE";
            overallStatus = "SUCCESS";
        }
        else if (stagingRows > 0 && migrationRows > 0 && sqlMigrationCompleted)
        {
            migrationStatus = "SUCCESS";
            overallStatus = "SUCCESS";
        }
        else
        {
            migrationStatus = "FAILED";
            overallStatus = "FAILED";
        }

        Console.WriteLine($"\n{new string('=', 60)}");
        Console.WriteLine($"CUSTOMER [{db}] {customerCode} - COMPLETE MIGRATION FINISHED");
        Console.WriteLine(new string('=', 60));
        Console.WriteLine($"OVERALL STATUS: {overallStatus}");
        Console.WriteLine($"Staging Tables processed: {tablesProcessed}");
        Console.WriteLine($"Staging Total rows: {stagingRows:N0}");
        Console.WriteLine($"SQL Files executed: {sqlFilesExecuted}");
        Console.WriteLine($"SQL Files failed: {sqlFilesFailed}");
        Console.WriteLine($"Migration Total rows: {migrationRows:N0}");
        Console.WriteLine($"Migration Status: {migrationStatus}");
        Console.WriteLine($"Entity ID: {entityId}");
        Console.WriteLine($"Migration LoadID: {currentLoadId}");
        Console.WriteLine($"Migration SessionID: {currentSessionId}");
        Console.WriteLine($"Staging LoadID: {stagingLoadId}");

        if (stagingRows > 0 && migrationRows == 0)
        {
            Console.WriteLine("WARNING: Staging data was processed but no migration rows were created!");
            Console.WriteLine("This indicates a migration failure despite successful SQL execution.");
        }

        if (migrationStats != null && migrationStats.Tables.Count > 0)
        {
            customerLogger.LogInformation("Migration table breakdown:");
            foreach (var (tableName, metrics) in migrationStats.Tables)
            {
                customerLogger.LogInformation("  {Table}: {Rows:N0} rows", tableName, metrics.RowsInserted);
            }
        }

        Console.WriteLine(new string('=', 60));
        return overallStatus;
    }
}
