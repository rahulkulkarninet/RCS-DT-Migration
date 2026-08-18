using System.Data;
using Microsoft.Extensions.Logging;
using RcsDtMigration.Common;
using RcsDtMigration.Interaction;
using RcsDtMigration.Models;
using RcsDtMigration.SqlMigration;

namespace RcsDtMigration.Orchestration;

/// <summary>Coordinates customer SQL migration orchestration and result aggregation. Ported from services/workflows/customer_sql_workflow_service.py.</summary>
public class CustomerSqlWorkflowService
{
    public CustomerMigrationResult ExecuteMixedSqlMethods(
        CustomerProcessor processor, string customerCode, string db, ILogger customerLogger,
        Dictionary<string, string> customerPaths, CustomerMigrationResult stagingResult)
    {
        customerLogger.LogInformation("{Bar}", new string('=', 60));
        customerLogger.LogInformation("STARTING MIXED SQL EXECUTION FOR CUSTOMER [{Db}] {CustomerCode}", db, customerCode);
        customerLogger.LogInformation("Files 1-75: SqlClient | File 76: SQLCMD");
        customerLogger.LogInformation("{Bar}", new string('=', 60));

        try
        {
            if (!InitializeSqlManagerStep(processor, customerCode, db, customerLogger))
            {
                return CreateSqlFailureResult(customerCode, db, customerPaths, "initialization_failed");
            }

            var statusUpdateResult = processor.UpdateRcAccountExtractMaStatus(customerLogger);
            if (!statusUpdateResult.Success)
            {
                var failureResult = CreateSqlFailureResult(customerCode, db, customerPaths, "ma_status_update_failed", statusUpdateResult.Error ?? "Unknown error");
                failureResult.MaStatusUpdate = statusUpdateResult;
                return failureResult;
            }

            var statusCheckResult = processor.CheckStatusCodesStep(customerCode, db, customerLogger, statusUpdateResult);

            Console.WriteLine($"\n{new string('=', 50)}");
            Console.WriteLine($"STATUS CHECK COMPLETE FOR CUSTOMER: [{db}] {customerCode}");
            Console.WriteLine($"Result: {statusCheckResult.StatusMessage}");
            Console.WriteLine($"Invalid statuses found: {statusCheckResult.InvalidStatuses.Count}");
            Console.WriteLine(new string('=', 50));

            if (!processor.ApprovalPolicy.Confirm("Continue after status check?", Gates.Sql))
            {
                customerLogger.LogInformation("Not approved after status check; stopping customer");
                var failureResult = CreateSqlFailureResult(customerCode, db, customerPaths, "user_stopped_after_status_check");
                failureResult.MaStatusUpdate = statusUpdateResult;
                failureResult.StatusCheck = statusCheckResult;
                return failureResult;
            }

            var preparedSql = PrepareSqlFilesStep(processor, customerCode, db, customerLogger);
            if (preparedSql is null)
            {
                return CreateSqlFailureResult(customerCode, db, customerPaths, "sql_preparation_failed");
            }

            var sqlExportPath = ExportSqlFilesStep(processor, customerCode, db, customerLogger, customerPaths, preparedSql);
            if (sqlExportPath is null)
            {
                return CreateSqlFailureResult(customerCode, db, customerPaths, "sql_export_failed");
            }

            var mixedExecutionResults = ExecuteSqlFilesStep(processor, customerCode, db, customerLogger, sqlExportPath);
            var migrationStats = CollectMigrationMetricsStep(processor, customerCode, db, customerLogger);

            var finalResult = ProcessSqlExecutionResultsStep(
                processor, customerCode, db, customerLogger, mixedExecutionResults, migrationStats, sqlExportPath, customerPaths);
            finalResult.MaStatusUpdate = statusUpdateResult;
            finalResult.StatusCheck = statusCheckResult;
            return finalResult;
        }
        catch (Exception e)
        {
            customerLogger.LogError("Error during mixed SQL execution for [{Db}] customer {CustomerCode}: {Error}", db, customerCode, e.Message);
            return CreateSqlFailureResult(customerCode, db, customerPaths, "unexpected_error", e.Message);
        }
    }

    public bool InitializeSqlManagerStep(CustomerProcessor processor, string customerCode, string db, ILogger customerLogger)
    {
        customerLogger.LogInformation("Step 1: Initializing SQL Migration Manager...");

        processor.SqlManager = new SqlMigrationManager(
            processor.Environment, processor.LoggerFactory,
            loadId: int.Parse(processor.CurrentLoadId!), sessionId: processor.CurrentSessionId,
            entityId: processor.EntityId, sharedDbHelper: processor.SharedDbHelper,
            sharedConfigParser: processor.Config, customerCode: customerCode, dbName: db,
            runId: processor.RunId, resumeLoadId: processor.ResumeLoadId);

        if (!processor.SqlManager.Initialize())
        {
            customerLogger.LogError("Failed to initialize SQL Migration Manager");
            return false;
        }
        return true;
    }

    public OrderedDictionary<string, SqlFileInfo>? PrepareSqlFilesStep(CustomerProcessor processor, string customerCode, string db, ILogger customerLogger)
    {
        customerLogger.LogInformation("Step 3: Preparing SQL files with variable replacement...");

        var preparedSql = processor.SqlManager!.PrepareSqlForExecution();
        var readyFiles = preparedSql.Values.Count(f => f.ReadyForExecution);
        customerLogger.LogInformation("Prepared {Total} files, {Ready} ready for execution", preparedSql.Count, readyFiles);

        return readyFiles > 0 ? preparedSql : null;
    }

    public string? ExportSqlFilesStep(
        CustomerProcessor processor, string customerCode, string db, ILogger customerLogger,
        Dictionary<string, string> customerPaths, OrderedDictionary<string, SqlFileInfo> preparedSql)
    {
        customerLogger.LogInformation("Step 4: Exporting SQL files to customer folder...");

        var sqlExportPath = customerPaths["executed_queries"];
        customerLogger.LogInformation("Exporting SQL files to: {Path}", sqlExportPath);

        try
        {
            var exportResult = processor.SqlManager!.ExportPreparedSql(preparedSql, sqlExportPath);

            if (!exportResult.ExportSuccess || exportResult.ExportedFiles.Count == 0)
            {
                customerLogger.LogError("No files were exported successfully");
                return null;
            }

            customerLogger.LogInformation("Successfully exported {Count} SQL files", exportResult.ExportedFiles.Count);
            return sqlExportPath;
        }
        catch (Exception e)
        {
            customerLogger.LogError("Failed to export SQL files: {Error}", e.Message);
            return null;
        }
    }

    public MixedExecutionResult ExecuteSqlFilesStep(CustomerProcessor processor, string customerCode, string db, ILogger customerLogger, string sqlExportPath)
    {
        customerLogger.LogInformation("Step 5: Executing SQL files using mixed methods...");
        return processor.ExecuteMixedSqlMethodsInternal(sqlExportPath, customerLogger);
    }

    public MigrationMetricsResult CollectMigrationMetricsStep(CustomerProcessor processor, string customerCode, string db, ILogger customerLogger)
    {
        customerLogger.LogInformation("Step 6: Collecting migration metrics...");
        return processor.SqlManager!.CollectMigrationMetrics(int.Parse(processor.CurrentLoadId!), processor.CurrentSessionId, customerLogger);
    }

    public CustomerMigrationResult ProcessSqlExecutionResultsStep(
        CustomerProcessor processor, string customerCode, string db, ILogger customerLogger,
        MixedExecutionResult mixedExecutionResults, MigrationMetricsResult migrationStats,
        string sqlExportPath, Dictionary<string, string> customerPaths)
    {
        customerLogger.LogInformation("Step 7: Processing SQL execution results...");

        var executionResults = mixedExecutionResults.ExecutionResults ?? new();
        long totalMigrationRows = 0;

        if (migrationStats.Tables.Count > 0)
        {
            var financialColumns = processor.StagingProcessor!.GetAllPossibleFinancialColumns();
            var financialTables = GetFinancialTablesFromMetrics(processor, migrationStats.Tables);
            var numMigrationTables = migrationStats.Tables.Count;

            foreach (var (tableName, metrics) in migrationStats.Tables)
            {
                var rowsMigrated = metrics.RowsInserted;
                totalMigrationRows += rowsMigrated;

                Dictionary<string, object?>? executionTiming = null;
                foreach (var execResult in executionResults.Values)
                {
                    var execTableName = execResult.GetValueOrDefault("table_name") as string ?? "";
                    if (execTableName.Contains(tableName, StringComparison.OrdinalIgnoreCase))
                    {
                        executionTiming = execResult;
                        break;
                    }
                }

                DateTime startTime, endTime;
                double durationSeconds, rowsPerSecond;
                bool success;
                string errorMessage;

                var executed = executionTiming != null && executionTiming.GetValueOrDefault("executed") is true;
                if (executed)
                {
                    var timing = executionTiming!;
                    startTime = timing.GetValueOrDefault("start_time") as DateTime? ?? DateTime.Now;
                    endTime = timing.GetValueOrDefault("end_time") as DateTime? ?? DateTime.Now;
                    durationSeconds = (timing.GetValueOrDefault("execution_time") as double?) ?? 0;
                    rowsPerSecond = (timing.GetValueOrDefault("rows_per_second") as double?) ?? 0;
                    var error = timing.GetValueOrDefault("error") as string;
                    success = string.IsNullOrEmpty(error);
                    errorMessage = error ?? "";
                }
                else
                {
                    var totalMigrationExecutionTime = mixedExecutionResults.TotalExecutionTime ?? 0;
                    var perTableDuration = numMigrationTables > 0 ? Math.Round(totalMigrationExecutionTime / numMigrationTables, 2) : 0;

                    startTime = DateTime.Now.AddSeconds(-totalMigrationExecutionTime);
                    endTime = DateTime.Now;
                    durationSeconds = perTableDuration;
                    rowsPerSecond = Math.Round(totalMigrationExecutionTime > 0 ? rowsMigrated / totalMigrationExecutionTime : 0, 0);
                    success = metrics.QuerySuccessful;
                    errorMessage = "";
                }

                var migrationStat = new ProcessingStatRow
                {
                    RunId = processor.RunId,
                    StagingLoadId = processor.StagingLoadId,
                    CustomerCode = customerCode,
                    Db = db,
                    EntityId = processor.EntityId,
                    User = processor.User,
                    FromTable = metrics.FromTable,
                    TableName = $"DT_Migration_{tableName}",
                    FilesCount = 0,
                    CsvRows = 0,
                    RowsInserted = rowsMigrated,
                    StartTime = startTime,
                    EndTime = endTime,
                    DurationSeconds = Math.Round(durationSeconds, 2),
                    RowsPerSecond = Math.Round(rowsPerSecond, 0),
                    Success = success,
                    ErrorMessage = errorMessage,
                    MigrationLoadId = processor.CurrentLoadId,
                    MigrationSessionId = processor.CurrentSessionId,
                };

                foreach (var col in financialColumns)
                {
                    migrationStat.FinancialValues[col] = financialTables.TryGetValue(tableName, out var data) ? data.GetValueOrDefault(col) : null;
                }

                processor.ProcessingStats.Add(migrationStat);
                processor.MigrationProcessingStats.Add(migrationStat);
            }

            var summaryMetrics = migrationStats.Summary;

            var allStartTimes = executionResults.Values
                .Where(r => r.GetValueOrDefault("executed") is true && r.GetValueOrDefault("start_time") is DateTime)
                .Select(r => (DateTime)r["start_time"]!)
                .ToList();
            var allEndTimes = executionResults.Values
                .Where(r => r.GetValueOrDefault("executed") is true && r.GetValueOrDefault("end_time") is DateTime)
                .Select(r => (DateTime)r["end_time"]!)
                .ToList();

            DateTime migrationStartTime, migrationEndTime;
            double totalDuration;
            if (allStartTimes.Count > 0 && allEndTimes.Count > 0)
            {
                migrationStartTime = allStartTimes.Min();
                migrationEndTime = allEndTimes.Max();
                totalDuration = (migrationEndTime - migrationStartTime).TotalSeconds;
            }
            else
            {
                totalDuration = mixedExecutionResults.TotalExecutionTime ?? 0;
                migrationStartTime = DateTime.Now.AddSeconds(-totalDuration);
                migrationEndTime = DateTime.Now;
            }

            var aggregatedFinancial = new Dictionary<string, double?>();
            foreach (var col in financialColumns)
            {
                double total = 0.0;
                var hasData = false;
                foreach (var financialData in financialTables.Values)
                {
                    var value = financialData.GetValueOrDefault(col);
                    if (value.HasValue && value.Value != 0.0)
                    {
                        total += value.Value;
                        hasData = true;
                    }
                }
                aggregatedFinancial[col] = hasData ? total : null;
            }

            var migrationSummaryStat = new ProcessingStatRow
            {
                RunId = processor.RunId,
                StagingLoadId = processor.StagingLoadId,
                CustomerCode = customerCode,
                Db = db,
                EntityId = processor.EntityId,
                User = processor.User,
                FromTable = "Multiple",
                TableName = "DT_Migration_Summary",
                FilesCount = 0,
                CsvRows = 0,
                RowsInserted = summaryMetrics.TotalRecordsMigrated > 0 ? summaryMetrics.TotalRecordsMigrated : totalMigrationRows,
                StartTime = migrationStartTime,
                EndTime = migrationEndTime,
                DurationSeconds = Math.Round(totalDuration, 2),
                RowsPerSecond = Math.Round(totalDuration > 0 ? totalMigrationRows / totalDuration : 0, 0),
                Success = summaryMetrics.FailedQueries == 0,
                ErrorMessage = summaryMetrics.FailedQueries > 0 ? $"Failed queries: {summaryMetrics.FailedQueries}" : "",
                MigrationLoadId = processor.CurrentLoadId,
                MigrationSessionId = processor.CurrentSessionId,
            };
            foreach (var col in financialColumns)
            {
                migrationSummaryStat.FinancialValues[col] = aggregatedFinancial.GetValueOrDefault(col);
            }

            processor.MigrationProcessingStats.Add(migrationSummaryStat);
            customerLogger.LogInformation("Migration metrics processed: {Tables} tables, {Rows:N0} total records", numMigrationTables, totalMigrationRows);
        }
        else
        {
            customerLogger.LogWarning("No migration metrics collected - creating basic summary");

            var financialColumns = processor.StagingProcessor!.GetAllPossibleFinancialColumns();
            var fallbackStat = new ProcessingStatRow
            {
                RunId = processor.RunId,
                StagingLoadId = processor.StagingLoadId,
                CustomerCode = customerCode,
                Db = db,
                EntityId = processor.EntityId,
                User = processor.User,
                FromTable = null,
                TableName = "DT_Migration_NoMetrics",
                Success = true,
                ErrorMessage = "Migration completed but no metrics collected",
                StartTime = DateTime.Now,
                EndTime = DateTime.Now,
                MigrationLoadId = processor.CurrentLoadId,
                MigrationSessionId = processor.CurrentSessionId,
            };
            foreach (var col in financialColumns) fallbackStat.FinancialValues[col] = null;
            processor.MigrationProcessingStats.Add(fallbackStat);
        }

        var sqlExecuted = executionResults.Values.Count(r => r.GetValueOrDefault("executed") is true && r.GetValueOrDefault("error") is null or "");
        var sqlFailed = executionResults.Values.Count(r =>
            (r.GetValueOrDefault("error") is string err && err.Length > 0)
            || (r.GetValueOrDefault("executed") is not true && r.GetValueOrDefault("skipped") is not true));

        var actualMigrationRows = migrationStats.Tables.Values.Sum(m => m.RowsInserted);
        if (actualMigrationRows == 0 && migrationStats.Summary.TotalRecordsMigrated > 0)
        {
            actualMigrationRows = migrationStats.Summary.TotalRecordsMigrated;
        }

        customerLogger.LogInformation("\n{Bar}", new string('=', 60));
        customerLogger.LogInformation("MIXED SQL EXECUTION COMPLETED FOR CUSTOMER [{Db}] {CustomerCode}", db, customerCode);
        customerLogger.LogInformation("{Bar}", new string('=', 60));
        customerLogger.LogInformation("Files 1-75 (SqlClient): {Count} executed", mixedExecutionResults.PyodbcExecuted ?? 0);
        customerLogger.LogInformation("File 76 (SQLCMD): {Count} executed", mixedExecutionResults.SqlcmdExecuted ?? 0);
        customerLogger.LogInformation("Total SQL Files Executed: {Executed}/{Total}", sqlExecuted, executionResults.Count);
        customerLogger.LogInformation("Total SQL Files Failed: {Failed}", sqlFailed);
        customerLogger.LogInformation("Actual Migration Rows: {Rows:N0}", actualMigrationRows);
        customerLogger.LogInformation("Migration Tables Processed: {Count}", migrationStats.Tables.Count);

        var migrationSuccess = sqlFailed == 0 && sqlExecuted > 0;

        if (processor.ProcessingStats.Count > 0)
        {
            var financialColumns = processor.StagingProcessor!.GetAllPossibleFinancialColumns();
            var processingStatsTable = ProcessingStatsTableBuilder.Build(processor.ProcessingStats, financialColumns);
            var (success, _) = processor.SharedDbHelper!.BulkInsertFrame(processingStatsTable, "RC_Processing_Stats");

            if (success)
            {
                customerLogger.LogInformation("{CustomerCode} - Saved {Count} processing records to database", customerCode, processor.ProcessingStats.Count);

                var reportsPath = customerPaths.GetValueOrDefault("reports", customerPaths.GetValueOrDefault("customer_root", ""));
                var csvFilePath = Path.Combine(reportsPath, $"{db}_{customerCode}_processing_stats.csv");
                WriteProcessingStatsCsv(processingStatsTable, csvFilePath);
                customerLogger.LogInformation("{CustomerCode} - Exported processing stats to: {Path}", customerCode, csvFilePath);
            }
            else
            {
                customerLogger.LogError("{CustomerCode} - Failed to save processing records to database", customerCode);
            }
        }

        return new CustomerMigrationResult
        {
            CustomerCode = customerCode,
            Db = db,
            SqlMigrationCompleted = migrationSuccess,
            SqlExecutionResults = mixedExecutionResults,
            SqlFilesExecuted = sqlExecuted,
            SqlFilesFailed = sqlFailed,
            SqlTotalRowsAffected = actualMigrationRows,
            MigrationStats = migrationStats,
            MigrationProcessingStats = processor.MigrationProcessingStats.ToList(),
            SqlExportPath = sqlExportPath,
            ExecutionMethod = "mixed_pyodbc_sqlcmd",
        };
    }

    public CustomerMigrationResult CreateSqlFailureResult(string customerCode, string db, Dictionary<string, string>? customerPaths, string reason, string error = "")
    {
        var sqlExportPath = customerPaths?.GetValueOrDefault("executed_queries", "") ?? "";

        return new CustomerMigrationResult
        {
            CustomerCode = customerCode,
            Db = db,
            SqlMigrationCompleted = false,
            SqlMigrationError = string.IsNullOrEmpty(error) ? reason : $"{reason}: {error}",
            SqlExportPath = sqlExportPath,
            ExecutionMethod = "mixed_pyodbc_sqlcmd",
        };
    }

    public Dictionary<string, Dictionary<string, double?>> GetFinancialTablesFromMetrics(
        CustomerProcessor processor, Dictionary<string, TableMigrationMetrics> tableMetrics)
    {
        var financialTables = new Dictionary<string, Dictionary<string, double?>>();
        var financialColumns = processor.StagingProcessor!.GetAllPossibleFinancialColumns();

        foreach (var (tableName, metrics) in tableMetrics)
        {
            var tableFinancialData = new Dictionary<string, double?>();
            var hasFinancialData = false;

            foreach (var col in financialColumns)
            {
                var value = metrics.GetResultColumn(col);
                tableFinancialData[col] = value;
                if (value.HasValue && value.Value != 0.0) hasFinancialData = true;
            }

            if (hasFinancialData)
            {
                financialTables[tableName] = tableFinancialData;
                processor.Logger.LogDebug("Table {Table} has financial data: {Data}", tableName, tableFinancialData);
            }
        }

        return financialTables;
    }

    private static void WriteProcessingStatsCsv(DataTable table, string path)
    {
        using var writer = new StreamWriter(path, false);
        writer.WriteLine(string.Join(",", table.Columns.Cast<DataColumn>().Select(c => c.ColumnName)));
        foreach (DataRow row in table.Rows)
        {
            writer.WriteLine(string.Join(",", row.ItemArray.Select(v => CsvEscape(v?.ToString() ?? ""))));
        }
    }

    private static string CsvEscape(string value)
        => value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
}
