using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Orchestration;

/// <summary>Encapsulates customer-level orchestration for staging and migration flow. Ported from services/orchestration/customer_lifecycle_service.py.</summary>
public class CustomerLifecycleService
{
    /// <summary>Process from staging area to migration area for all customers.</summary>
    public Dictionary<string, CustomerMigrationResult> ProcessStagingToMigration(CustomerProcessor processor, bool validateOnly = false)
    {
        var customerGroups = processor.GroupFilesByCustomer();
        processor.Logger.LogInformation("Found {Count} customers to process", customerGroups.Count);

        var validationResults = processor.ValidateCustomersAgainstEntityMapping(customerGroups);
        var validCustomers = validationResults.Where(kv => kv.Value).Select(kv => kv.Key).ToList();
        var invalidCustomers = validationResults.Where(kv => !kv.Value).Select(kv => kv.Key).ToList();

        if (invalidCustomers.Count > 0)
        {
            processor.Logger.LogWarning("Invalid customers (not in entity mapping): {Customers}", string.Join(", ", invalidCustomers));
        }

        if (validateOnly)
        {
            // Not reachable from Run_Migration.py's entry point (always called with the default,
            // validate_only=False); kept only for parity with the Python signature.
            processor.Logger.LogInformation("Validation results: {Results}", string.Join(", ", validationResults.Select(kv => $"{kv.Key}={kv.Value}")));
            return new Dictionary<string, CustomerMigrationResult>();
        }

        var customerResults = new Dictionary<string, CustomerMigrationResult>();

        // Phase 1: run setup (LoadID/SessionID/EntityID/paths/logger) for every customer up
        // front, before any staging happens. EntityID resolution only needs each customer's
        // RC_ACCOUNT_EXTRACT CSV parsed in memory (GetClientCodesFromAccountExtract), not
        // staged in the DB, so this is safe to do for the whole batch before staging begins.
        var contexts = new List<CustomerBatchContext>();

        for (var i = 0; i < validCustomers.Count; i++)
        {
            var customerCode = validCustomers[i];
            var db = customerGroups[customerCode].Db ?? "";
            var files = customerGroups[customerCode].Files;

            processor.Logger.LogInformation("{Bar}", new string('#', 60));
            processor.Logger.LogInformation("SETUP {I}/{Total}: [{Db}] {CustomerCode}", i + 1, validCustomers.Count, db, customerCode);
            processor.Logger.LogInformation("{Bar}", new string('#', 60));

            processor.GetClientCodesFromAccountExtract(files);
            var setupResult = processor.SetupCustomerMigration(customerCode, db);

            if (!setupResult.SetupSuccess)
            {
                customerResults[customerCode] = new CustomerMigrationResult
                {
                    CustomerCode = customerCode,
                    Db = db,
                    EntityId = setupResult.EntityId,
                    OverallStatus = "FAILED",
                    SetupFailed = true,
                    Error = setupResult.Error ?? "Migration setup failed",
                    ProcessingSuccess = false,
                };
                continue;
            }

            var output = processor.StagingProcessor!.FilePaths["output"];
            var customerPaths = processor.CreateCustomerDirectories(customerCode, db, output, setupResult.EntityId, setupResult.LoadId, setupResult.SessionId);
            var customerLogger = processor.SetupCustomerLogger(customerCode, db, customerPaths, setupResult.EntityId, setupResult.LoadId, setupResult.SessionId);

            contexts.Add(new CustomerBatchContext
            {
                CustomerCode = customerCode,
                Db = db,
                Files = files,
                SetupResult = setupResult,
                CustomerPaths = customerPaths,
                CustomerLogger = customerLogger,
            });
        }

        // Staging tables are never truncated by the app. RC_* rows accumulate across runs;
        // each migration file scopes to the right rows via {{ClientCode}}, not via a clean
        // table. Re-running for the same customer without clearing their old staged rows
        // first will duplicate that customer's data in the destination tables.
        // Phase 2: staging load + SQL migration, still one customer at a time - each customer's
        // migration files are scoped by {{ClientCode}} now that staging holds every customer's
        // rows simultaneously (see the 76 migration SQL files).
        for (var i = 0; i < contexts.Count; i++)
        {
            var context = contexts[i];
            var customerCode = context.CustomerCode;
            var db = context.Db;

            processor.Logger.LogInformation("{Bar}", new string('#', 60));
            processor.Logger.LogInformation("CUSTOMER {I}/{Total}: [{Db}] {CustomerCode}", i + 1, contexts.Count, db, customerCode);
            processor.Logger.LogInformation("{Bar}", new string('#', 60));

            // Restore this customer's setup output onto the shared processor state - every
            // workflow service (staging/SQL/summary) reads processor.EntityId/CurrentLoadId/etc.
            // directly, so this is the seam that makes per-customer isolation work again now
            // that setup no longer runs immediately before this same customer's own work.
            processor.EntityId = context.SetupResult.EntityId;
            processor.CurrentLoadId = context.SetupResult.LoadId;
            processor.CurrentSessionId = context.SetupResult.SessionId;
            processor.StagingLoadId = context.SetupResult.StagingLoadId;
            processor.ProcessingStats.Clear();
            processor.MigrationProcessingStats.Clear();

            try
            {
                var stagingResult = processor.ProcessCustomerStaging(customerCode, db, context.Files, context.CustomerLogger!, context.CustomerPaths!);
                var migrationResult = processor.ExecuteMixedSqlMethods(customerCode, db, context.CustomerLogger!, context.CustomerPaths!, stagingResult);

                var combinedResult = MergeResults(stagingResult, migrationResult);
                combinedResult.OverallStatus = processor.PrintCustomerCompletionSummary(customerCode, db, combinedResult, context.CustomerLogger!);

                customerResults[customerCode] = combinedResult;
            }
            catch (Exception e)
            {
                processor.Logger.LogError("Unexpected error processing [{Db}] customer {CustomerCode}: {Error}", db, customerCode, e.Message);

                customerResults[customerCode] = new CustomerMigrationResult
                {
                    CustomerCode = customerCode,
                    Db = db,
                    EntityId = processor.EntityId,
                    OverallStatus = "FAILED",
                    ProcessingSuccess = false,
                    Error = e.Message,
                    SqlMigrationCompleted = false,
                    SqlMigrationError = e.Message,
                };

                processor.CleanupCustomerMigration(context.SetupResult.LoadId, context.SetupResult.SessionId, rollback: true);
            }
            finally
            {
                processor.CleanupCustomerLogger(context.CustomerLogger!);
            }
        }

        return customerResults;
    }

    /// <summary>Mirrors Python's {**staging_result, **migration_result}: the SQL result's fields win on overlap.</summary>
    private static CustomerMigrationResult MergeResults(CustomerMigrationResult staging, CustomerMigrationResult sql)
    {
        staging.SqlMigrationCompleted = sql.SqlMigrationCompleted;
        staging.SqlMigrationError = sql.SqlMigrationError;
        staging.SqlExecutionResults = sql.SqlExecutionResults;
        staging.SqlFilesExecuted = sql.SqlFilesExecuted;
        staging.SqlFilesFailed = sql.SqlFilesFailed;
        staging.SqlTotalRowsAffected = sql.SqlTotalRowsAffected;
        staging.MigrationStats = sql.MigrationStats;
        staging.MigrationProcessingStats = sql.MigrationProcessingStats;
        staging.SqlExportPath = sql.SqlExportPath;
        staging.ExecutionMethod = sql.ExecutionMethod;
        staging.MaStatusUpdate = sql.MaStatusUpdate;
        staging.StatusCheck = sql.StatusCheck;
        if (!string.IsNullOrEmpty(sql.Db)) staging.Db = sql.Db;
        return staging;
    }
}
