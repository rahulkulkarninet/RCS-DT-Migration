using Microsoft.Extensions.Logging;
using RcsDtMigration.Common;
using RcsDtMigration.Models;
using RcsDtMigration.SqlMigration;

namespace RcsDtMigration.Orchestration;

/// <summary>
/// Encapsulates mixed SQL execution orchestration: files 1-75 via Microsoft.Data.SqlClient
/// (per-file transactions, checkpointed), file 76 via sqlcmd. Ported from
/// services/execution/migration_execution_service.py.
/// </summary>
public class MigrationExecutionService
{
    public MixedExecutionResult ExecuteMixedSqlMethodsInternal(
        SqlMigrationManager sqlManager, string exportFolderPath, ILogger customerLogger)
    {
        try
        {
            var sqlFiles = sqlManager.ScanExportedSqlFiles(exportFolderPath);

            var sqlClientFiles = new OrderedDictionary<string, SqlFileInfo>();
            var sqlcmdFiles = new OrderedDictionary<string, SqlFileInfo>();

            foreach (var (key, fileInfo) in sqlFiles)
            {
                if (fileInfo.Sequence is >= 1 and <= 75) sqlClientFiles[key] = fileInfo;
                else if (fileInfo.Sequence == 76) sqlcmdFiles[key] = fileInfo;
                else customerLogger.LogWarning("File sequence {Sequence} outside expected range (1-76): {File}", fileInfo.Sequence, fileInfo.Filename);
            }

            customerLogger.LogInformation("Split files: {SqlClient} for SqlClient (1-75), {Sqlcmd} for SQLCMD (76)", sqlClientFiles.Count, sqlcmdFiles.Count);

            var executionResults = new OrderedDictionary<string, SqlExecutionResult>();
            var pyodbcBreakdown = new MethodBreakdown { Files = sqlClientFiles.Count };
            var sqlcmdBreakdown = new MethodBreakdown { Files = sqlcmdFiles.Count };
            var pyodbcExecuted = 0;
            var sqlcmdExecuted = 0;
            var totalStartTime = DateTime.UtcNow;

            // Phase 1: files 1-75 via SqlClient, per-file transaction control.
            if (sqlClientFiles.Count > 0)
            {
                customerLogger.LogInformation("Phase 1: Executing {Count} files (sequences 1-75) using SqlClient...", sqlClientFiles.Count);

                var sqlClientResults = sqlManager.ExecuteWithSqlClient(sqlClientFiles, dryRun: false, continueOnError: false);

                foreach (var (key, result) in sqlClientResults)
                {
                    executionResults[key] = result;
                    if (result.Executed && result.Error is null) { pyodbcBreakdown.Success++; pyodbcExecuted++; }
                    else pyodbcBreakdown.Failed++;
                }

                var sqlClientSuccess = sqlClientResults.Values.All(r => r.Executed && r.Error is null);
                if (!sqlClientSuccess)
                {
                    customerLogger.LogError("SqlClient phase (files 1-75) failed - stopping execution");
                    var failed = sqlClientResults.Values.Where(r => r.Error != null || !r.Executed)
                        .Select(r => $"Seq {r.Sequence}: {r.TableName}");
                    customerLogger.LogError("Failed SqlClient files: {Files}", string.Join(", ", failed));

                    foreach (var (key, fileInfo) in sqlcmdFiles)
                    {
                        executionResults[key] = new SqlExecutionResult
                        {
                            Sequence = fileInfo.Sequence,
                            TableName = fileInfo.TableName,
                            Subfolder = fileInfo.Subfolder,
                            FilePath = fileInfo.Path,
                            Method = "sqlcmd_skipped",
                            Executed = false,
                            Error = "Skipped due to SqlClient phase failure",
                            Skipped = true,
                        };
                        sqlcmdBreakdown.Failed++;
                    }

                    return new MixedExecutionResult
                    {
                        ExecutionResults = ToDictOfDict(executionResults),
                        PyodbcExecuted = pyodbcExecuted,
                        SqlcmdExecuted = sqlcmdExecuted,
                        TotalExecutionTime = (DateTime.UtcNow - totalStartTime).TotalSeconds,
                        MethodBreakdown = new MixedExecutionMethodBreakdown { Pyodbc = pyodbcBreakdown, Sqlcmd = sqlcmdBreakdown },
                    };
                }

                customerLogger.LogInformation("Phase 1 SUCCESS: All {Count} SqlClient files executed successfully", sqlClientFiles.Count);
            }

            // Phase 2: file 76 via sqlcmd.
            if (sqlcmdFiles.Count > 0)
            {
                customerLogger.LogInformation("Phase 2: Executing {Count} files (sequence 76) using SQLCMD...", sqlcmdFiles.Count);

                // Brief delay to ensure the SqlClient phase's transactions are fully committed.
                Thread.Sleep(TimeSpan.FromSeconds(2));

                var sqlcmdResults = sqlManager.ExecuteWithSqlcmd(sqlcmdFiles, dryRun: false, continueOnError: false, useMasterFile: false);

                foreach (var (key, result) in sqlcmdResults)
                {
                    executionResults[key] = result;
                    if (result.Executed && result.Error is null) { sqlcmdBreakdown.Success++; sqlcmdExecuted++; }
                    else sqlcmdBreakdown.Failed++;
                }

                var sqlcmdSuccess = sqlcmdResults.Values.All(r => r.Executed && r.Error is null);
                if (sqlcmdSuccess)
                {
                    customerLogger.LogInformation("Phase 2 SUCCESS: All {Count} SQLCMD files executed successfully", sqlcmdFiles.Count);
                }
                else
                {
                    customerLogger.LogError("Phase 2 FAILED: SQLCMD execution failed");
                    var failed = sqlcmdResults.Values.Where(r => r.Error != null || !r.Executed)
                        .Select(r => $"Seq {r.Sequence}: {r.TableName}");
                    customerLogger.LogError("Failed SQLCMD files: {Files}", string.Join(", ", failed));
                }
            }

            var totalExecutionTime = (DateTime.UtcNow - totalStartTime).TotalSeconds;

            customerLogger.LogInformation("Execution method breakdown:");
            customerLogger.LogInformation("  SqlClient (1-75): {Success} success, {Failed} failed", pyodbcBreakdown.Success, pyodbcBreakdown.Failed);
            customerLogger.LogInformation("  SQLCMD (76): {Success} success, {Failed} failed", sqlcmdBreakdown.Success, sqlcmdBreakdown.Failed);

            return new MixedExecutionResult
            {
                ExecutionResults = ToDictOfDict(executionResults),
                PyodbcExecuted = pyodbcExecuted,
                SqlcmdExecuted = sqlcmdExecuted,
                TotalExecutionTime = totalExecutionTime,
                MethodBreakdown = new MixedExecutionMethodBreakdown { Pyodbc = pyodbcBreakdown, Sqlcmd = sqlcmdBreakdown },
            };
        }
        catch (Exception e)
        {
            customerLogger.LogError("Error in mixed SQL execution: {Error}", e.Message);
            return new MixedExecutionResult
            {
                ExecutionResults = new(),
                PyodbcExecuted = 0,
                SqlcmdExecuted = 0,
                TotalExecutionTime = 0,
                Error = e.Message,
                MethodBreakdown = new MixedExecutionMethodBreakdown
                {
                    Pyodbc = new MethodBreakdown(),
                    Sqlcmd = new MethodBreakdown(),
                },
            };
        }
    }

    private static Dictionary<string, Dictionary<string, object?>> ToDictOfDict(OrderedDictionary<string, SqlExecutionResult> results)
    {
        var dict = new Dictionary<string, Dictionary<string, object?>>();
        foreach (var (key, r) in results)
        {
            dict[key] = new Dictionary<string, object?>
            {
                ["execution_order"] = r.ExecutionOrder,
                ["sequence"] = r.Sequence,
                ["table_name"] = r.TableName,
                ["executed"] = r.Executed,
                ["rows_affected"] = r.RowsAffected,
                ["execution_time"] = r.ExecutionTimeSeconds,
                ["start_time"] = r.StartTime,
                ["end_time"] = r.EndTime,
                ["rows_per_second"] = r.RowsPerSecond,
                ["error"] = r.Error,
                ["skipped"] = r.Skipped,
            };
        }
        return dict;
    }
}
