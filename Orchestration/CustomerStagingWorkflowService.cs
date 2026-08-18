using Microsoft.Extensions.Logging;
using RcsDtMigration.Interaction;

namespace RcsDtMigration.Orchestration;

/// <summary>Coordinates interactive staging workflow and table-level processing. Ported from services/workflows/customer_staging_workflow_service.py.</summary>
public class CustomerStagingWorkflowService
{
    public CustomerMigrationResult ProcessCustomerStaging(
        CustomerProcessor processor, string customerCode, string db, List<string> files,
        ILogger customerLogger, Dictionary<string, string> customerPaths)
    {
        customerLogger.LogInformation("{Bar}", new string('=', 70));
        customerLogger.LogInformation("PROCESSING CUSTOMER: [{Db}] {CustomerCode}", db, customerCode);
        customerLogger.LogInformation("{Bar}", new string('=', 70));

        var validation = ValidateCustomerFilesStep(processor, customerCode, db, files, customerLogger);
        if (validation.ValidTables.Count == 0)
        {
            return CreateStagingFailureResult(processor, customerCode, db, "no_valid_tables", validation);
        }

        if (!CheckExistingCustomerDataStep(processor, customerCode, db, customerLogger))
        {
            return CreateStagingFailureResult(processor, customerCode, db, "existing_data_declined");
        }

        Console.WriteLine($"\n{new string('=', 50)}");
        Console.WriteLine($"STAGING READY FOR CUSTOMER: [{db}] {customerCode}");
        Console.WriteLine($"Valid tables: {validation.ValidTables.Count}");
        Console.WriteLine($"Total expected rows: {validation.TotalExpectedRows:N0}");
        Console.WriteLine(new string('=', 50));

        if (!processor.ApprovalPolicy.Confirm("Continue with staging process?", Gates.Staging))
        {
            customerLogger.LogInformation("Staging process not approved; skipping customer");
            return CreateStagingFailureResult(processor, customerCode, db, "user_skipped");
        }

        customerLogger.LogInformation("DB: {Db}", db);
        customerLogger.LogInformation("Customer: {CustomerCode}", customerCode);
        customerLogger.LogInformation("Entity ID: {EntityId}", processor.EntityId);
        customerLogger.LogInformation("Migration LoadID: {LoadId}", processor.CurrentLoadId);
        customerLogger.LogInformation("Migration SessionID: {SessionId}", processor.CurrentSessionId);
        customerLogger.LogInformation("Staging LoadID: {StagingLoadId}\n", processor.StagingLoadId);

        return ProcessCustomerTablesStep(processor, customerCode, db, files, customerLogger, customerPaths, validation);
    }

    public FileValidationResult ValidateCustomerFilesStep(
        CustomerProcessor processor, string customerCode, string db, List<string> files, ILogger customerLogger)
    {
        customerLogger.LogInformation("Step 1: Validating customer files...");
        var validation = processor.CustomerFileService.ValidateCustomerFiles(processor, customerCode, db, files);

        if (validation.InvalidFiles.Count > 0)
        {
            customerLogger.LogWarning("[{Db}] Customer {CustomerCode} has {Count} invalid files", db, customerCode, validation.InvalidFiles.Count);
            foreach (var filePath in validation.InvalidFiles)
            {
                customerLogger.LogWarning("  Invalid file: {File}", filePath);
            }
        }

        return validation;
    }

    /// <summary>
    /// Staging tables are no longer truncated between runs (see CustomerLifecycleService), so a
    /// customer re-run on top of their own still-staged rows would duplicate their data in the
    /// destination tables. Warn and require confirmation before loading if that's the case.
    /// Returns true to proceed with staging, false to skip this customer.
    /// </summary>
    public bool CheckExistingCustomerDataStep(
        CustomerProcessor processor, string customerCode, string db, ILogger customerLogger)
    {
        customerLogger.LogInformation("Step 2: Checking for existing staged data...");

        long existingRows;
        try
        {
            var table = processor.Config.DbHelper!.ExecuteQuery(
                "SELECT COUNT(*) AS Cnt FROM RC_ACCOUNT_EXTRACT WHERE Client_Code = @ClientCode",
                new Dictionary<string, object?> { ["ClientCode"] = customerCode });
            existingRows = Convert.ToInt64(table.Rows[0]["Cnt"]);
        }
        catch (Exception e)
        {
            customerLogger.LogWarning(
                "Could not check for existing staged data for [{Db}] {CustomerCode}: {Error}", db, customerCode, e.Message);
            return true;
        }

        if (existingRows == 0)
        {
            return true;
        }

        Console.WriteLine($"\n{new string('=', 60)}");
        Console.WriteLine($"WARNING: [{db}] {customerCode} already has {existingRows:N0} row(s) staged");
        Console.WriteLine("in RC_ACCOUNT_EXTRACT from a previous run. Staging tables are not truncated");
        Console.WriteLine("automatically, so continuing will add this run's CSVs on top of that data and");
        Console.WriteLine("will duplicate this customer's accounts/contacts/notes/etc. downstream.");
        Console.WriteLine(new string('=', 60));

        customerLogger.LogWarning(
            "[{Db}] {CustomerCode} already has {Rows} row(s) staged in RC_ACCOUNT_EXTRACT from a previous run",
            db, customerCode, existingRows);

        if (!processor.ApprovalPolicy.Confirm(
                $"Customer {customerCode} already has {existingRows:N0} staged row(s). Continue and load anyway?", Gates.Staging))
        {
            customerLogger.LogInformation("Staging declined due to existing staged data for [{Db}] {CustomerCode}; skipping customer", db, customerCode);
            return false;
        }

        return true;
    }

    public CustomerMigrationResult ProcessCustomerTablesStep(
        CustomerProcessor processor, string customerCode, string db, List<string> files,
        ILogger customerLogger, Dictionary<string, string> customerPaths, FileValidationResult validation)
    {
        customerLogger.LogInformation("Step 3: Processing customer tables...");

        try
        {
            var tableGroups = processor.StagingProcessor!.GroupFilesByTable(files);
            var financialColumns = processor.StagingProcessor.GetAllPossibleFinancialColumns();

            long totalRowsProcessed = 0, totalRowsInserted = 0;
            var tablesWithData = 0;
            var emptyTables = 0;
            var overallSuccess = true;

            foreach (var (tableName, tableFiles) in tableGroups)
            {
                var tableStartTime = DateTime.Now;
                var success = false;
                long rowsInserted = 0, csvRows = 0;
                var errorMessage = "";
                Dictionary<string, double> financialSummary = new();

                customerLogger.LogInformation("\nProcessing {Table} for customer {CustomerCode} ({Count} files)", tableName, customerCode, tableFiles.Count);

                try
                {
                    if (!processor.MemoryManager.CheckMemoryLimit())
                    {
                        customerLogger.LogWarning("High memory usage before processing {Table}", tableName);
                        GC.Collect();
                    }

                    var memoryBefore = processor.MemoryManager.GetMemoryUsage();
                    var loadResult = processor.StagingProcessor.LoadStagingFileGroup(tableFiles, tableName);
                    var memoryAfter = processor.MemoryManager.GetMemoryUsage();
                    customerLogger.LogInformation("Memory usage for {Table}: {Before:F1}% -> {After:F1}%", tableName, memoryBefore, memoryAfter);

                    csvRows = loadResult.RowsRead;
                    rowsInserted = loadResult.RowsInserted;
                    financialSummary = loadResult.FinancialSummary;
                    success = loadResult.Success;
                    errorMessage = loadResult.ErrorMessage;

                    if (loadResult.RowsRead == 0)
                    {
                        emptyTables++;
                        success = true;
                        rowsInserted = 0;
                        errorMessage = string.IsNullOrEmpty(errorMessage) ? "No data in files" : errorMessage;
                        processor.Logger.LogInformation("[NO DATA] [{Db}] {CustomerCode} - {Table}: No data to process (empty files)", db, customerCode, tableName);
                        processor.CustomerFileService.MoveFilesToCustomerFolder(processor, tableFiles, true, 0, customerPaths);
                    }
                    else
                    {
                        tablesWithData++;
                        totalRowsProcessed += csvRows;

                        if (success)
                        {
                            totalRowsInserted += rowsInserted;
                            processor.Logger.LogInformation("[SUCCESS] [{Db}] {CustomerCode} - {Table}: {Rows} rows inserted", db, customerCode, tableName, rowsInserted);
                            processor.CustomerFileService.MoveFilesToCustomerFolder(processor, tableFiles, true, rowsInserted, customerPaths);
                        }
                        else
                        {
                            overallSuccess = false;
                            errorMessage = string.IsNullOrEmpty(errorMessage) ? "Insert operation failed" : errorMessage;
                            processor.Logger.LogError("[FAILED] [{Db}] {CustomerCode} - {Table}: {Error}", db, customerCode, tableName, errorMessage);
                            processor.CustomerFileService.MoveFilesToCustomerFolder(processor, tableFiles, false, csvRows, customerPaths, errorMessage);
                        }
                    }
                }
                catch (Exception e)
                {
                    overallSuccess = false;
                    errorMessage = e.Message;
                    success = false;
                    processor.Logger.LogError("Error processing {Table} for [{Db}] customer {CustomerCode}: {Error}", tableName, db, customerCode, e.Message);
                    processor.CustomerFileService.MoveFilesToCustomerFolder(processor, tableFiles, false, 0, customerPaths, errorMessage);
                    GC.Collect();
                }

                var tableEndTime = DateTime.Now;
                var durationSeconds = (tableEndTime - tableStartTime).TotalSeconds;
                var rowsPerSecond = durationSeconds > 0 ? rowsInserted / durationSeconds : 0;

                var stat = new ProcessingStatRow
                {
                    RunId = processor.RunId,
                    StagingLoadId = processor.StagingLoadId,
                    CustomerCode = customerCode,
                    Db = db,
                    EntityId = processor.EntityId,
                    User = processor.User,
                    FromTable = null,
                    TableName = tableName,
                    FilesCount = tableFiles.Count,
                    CsvRows = csvRows,
                    RowsInserted = rowsInserted,
                    StartTime = tableStartTime,
                    EndTime = tableEndTime,
                    DurationSeconds = Math.Round(durationSeconds, 2),
                    RowsPerSecond = Math.Round(rowsPerSecond, 0),
                    Success = success,
                    ErrorMessage = errorMessage,
                    MigrationLoadId = processor.CurrentLoadId,
                    MigrationSessionId = processor.CurrentSessionId,
                };
                foreach (var col in financialColumns)
                {
                    stat.FinancialValues[col] = financialSummary.TryGetValue(col, out var v) ? v : null;
                }
                processor.ProcessingStats.Add(stat);

                customerLogger.LogInformation("[{Db}] {CustomerCode} - Completed {Table}: {Duration:F1}s, {Rate:F0} rows/sec\n",
                    db, customerCode, tableName, durationSeconds, rowsPerSecond);
            }

            if (tablesWithData > 0)
            {
                overallSuccess = processor.ProcessingStats.Where(s => s.RowsInserted > 0).All(s => s.Success);
            }
            else
            {
                overallSuccess = true;
            }

            if (overallSuccess)
            {
                customerLogger.LogInformation(totalRowsInserted > 0
                    ? "[SUCCESS] [{Db}] Customer {CustomerCode} completed successfully: {Rows} total rows inserted, {Empty} empty tables"
                    : "[SUCCESS] [{Db}] Customer {CustomerCode} completed successfully: No data to process (all tables empty)",
                    db, customerCode, totalRowsInserted, emptyTables);
            }
            else
            {
                customerLogger.LogWarning("[FAILED] [{Db}] Customer {CustomerCode} completed with issues", db, customerCode);
            }

            Console.WriteLine($"\n{new string('=', 60)}");
            Console.WriteLine($"CUSTOMER [{db}] {customerCode} - STAGING COMPLETE");
            Console.WriteLine(new string('=', 60));
            Console.WriteLine($"Tables processed: {tableGroups.Count}");
            Console.WriteLine($"Total rows staged: {processor.ProcessingStats.Sum(s => s.RowsInserted)}");
            Console.WriteLine($"Entity ID: {processor.EntityId}");
            Console.WriteLine($"Migration LoadID: {processor.CurrentLoadId}");
            Console.WriteLine($"Migration SessionID: {processor.CurrentSessionId}");
            Console.WriteLine($"Staging LoadID: {processor.StagingLoadId}");

            var tablesProcessed = new Dictionary<string, TableStagingResult>();
            foreach (var stat in processor.ProcessingStats)
            {
                tablesProcessed[stat.TableName] = new TableStagingResult
                {
                    RowsProcessed = stat.CsvRows,
                    RowsInserted = stat.RowsInserted,
                    InsertSuccess = stat.Success,
                    Status = stat.Success ? 1 : 0,
                };
            }

            return new CustomerMigrationResult
            {
                CustomerCode = customerCode,
                Db = db,
                EntityId = processor.EntityId,
                LoadId = processor.CurrentLoadId,
                SessionId = processor.CurrentSessionId,
                StagingLoadId = processor.StagingLoadId,
                TablesProcessed = tablesProcessed,
                TotalRowsProcessed = totalRowsProcessed,
                TotalRowsInserted = totalRowsInserted,
                ProcessingSuccess = overallSuccess,
                TablesWithData = tablesWithData,
                EmptyTables = emptyTables,
                CustomerPaths = customerPaths,
                ProcessingStats = processor.ProcessingStats.ToList(),
            };
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Unexpected error processing [{Db}] customer {CustomerCode}: {Error}", db, customerCode, e.Message);
            return CreateStagingFailureResult(processor, customerCode, db, "unexpected_error", error: e.Message);
        }
    }

    public CustomerMigrationResult CreateStagingFailureResult(
        CustomerProcessor processor, string customerCode, string db, string reason,
        FileValidationResult? validation = null, string error = "")
    {
        return new CustomerMigrationResult
        {
            CustomerCode = customerCode,
            Db = db,
            EntityId = processor.EntityId,
            ValidationFailed = reason == "no_valid_tables",
            ProcessingSuccess = false,
            StagingStatus = reason,
            ValidationDetails = validation,
            Error = error,
        };
    }
}
