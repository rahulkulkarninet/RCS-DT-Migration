using System.Data;
using Microsoft.Extensions.Logging;
using RcsDtMigration.Common;
using RcsDtMigration.Configuration;
using RcsDtMigration.Data;
using RcsDtMigration.Interaction;
using RcsDtMigration.Models;
using RcsDtMigration.SqlMigration;
using RcsDtMigration.Staging;

namespace RcsDtMigration.Orchestration;

/// <summary>
/// Process migration files on a customer-by-customer basis with full migration infrastructure.
/// Ported from customer_processor.py.
///
/// Scope note: Python kept ~40 thin wrapper methods here purely to preserve call sites during
/// its own internal service-extraction refactor (documented in SERVICE_BOUNDARY_MAP.md). That
/// constraint doesn't apply to a fresh codebase, so only the wrapper methods actually called
/// from *other* services (traced through every services/*.py file) are ported below; everywhere
/// else, services are called directly (e.g. processor.CustomerFileService.ValidateCustomerFiles).
/// </summary>
public class CustomerProcessor
{
    public string Environment { get; }
    public ILoggerFactory LoggerFactory { get; }
    public ILogger Logger { get; }
    public int? ResumeLoadId { get; }
    public ApprovalPolicy ApprovalPolicy { get; }
    public string RunId { get; }

    public DatabaseHelper? SharedDbHelper { get; private set; }
    public ConfigParser Config { get; private set; } = null!;
    public StagingProcessor? StagingProcessor { get; private set; }
    public RcsDtMigration.Diagnostics.MemoryManager MemoryManager { get; }
    public SqlMigrationManager? SqlManager { get; set; }
    public StatusService? StatusService { get; private set; }

    public MigrationExecutionService MigrationExecutionService { get; }
    public MigrationSetupService MigrationSetupService { get; }
    public CustomerIoService CustomerIoService { get; }
    public CustomerFileService CustomerFileService { get; }
    public CustomerSqlWorkflowService CustomerSqlWorkflowService { get; }
    public CustomerStatusWorkflowService CustomerStatusWorkflowService { get; }
    public CustomerStagingWorkflowService CustomerStagingWorkflowService { get; }
    public CustomerLifecycleService CustomerLifecycleService { get; }
    public CustomerSummaryService CustomerSummaryService { get; }

    public string? StagingLoadId { get; set; }
    public Dictionary<string, int> EntityMapping { get; } = new();
    public int? EntityId { get; set; }
    public string? CurrentLoadId { get; set; }
    public int? CurrentSessionId { get; set; }
    public string? User { get; set; }

    public List<ProcessingStatRow> ProcessingStats { get; } = new();
    public List<ProcessingStatRow> MigrationProcessingStats { get; } = new();

    /// <summary>Unique (Client_Code, Client_Group) pairs extracted from the current customer's RC_ACCOUNT_EXTRACT files.</summary>
    public DataTable? ClientCodesTable { get; private set; }

    public CustomerProcessor(string environment, ILoggerFactory loggerFactory, ApprovalPolicy? approvalPolicy = null, int? resumeLoadId = null)
    {
        Environment = environment;
        LoggerFactory = loggerFactory;
        Logger = loggerFactory.CreateLogger<CustomerProcessor>();
        ResumeLoadId = resumeLoadId;
        ApprovalPolicy = approvalPolicy ?? new ApprovalPolicy(logger: Logger);
        RunId = Guid.NewGuid().ToString();

        MemoryManager = new RcsDtMigration.Diagnostics.MemoryManager(loggerFactory.CreateLogger<RcsDtMigration.Diagnostics.MemoryManager>(), maxMemoryPercent: 80.0);

        MigrationExecutionService = new MigrationExecutionService();
        MigrationSetupService = new MigrationSetupService();
        CustomerIoService = new CustomerIoService();
        CustomerFileService = new CustomerFileService();
        CustomerSqlWorkflowService = new CustomerSqlWorkflowService();
        CustomerStatusWorkflowService = new CustomerStatusWorkflowService();
        CustomerStagingWorkflowService = new CustomerStagingWorkflowService();
        CustomerLifecycleService = new CustomerLifecycleService();
        CustomerSummaryService = new CustomerSummaryService();
    }

    public bool Initialize()
    {
        try
        {
            SharedDbHelper = new DatabaseHelper(Environment, LoggerFactory.CreateLogger<DatabaseHelper>());
            var connection = SharedDbHelper.GetConnection();
            if (connection is null)
            {
                Logger.LogError("Database connections not available");
                return false;
            }
            Logger.LogInformation("Shared database connections established");

            Config = new ConfigParser(Environment, LoggerFactory, sharedDbHelper: SharedDbHelper);
            Config.LoadConfigs();
            StatusService = new StatusService(SharedDbHelper);

            var user = SharedDbHelper.GetCurrentUsername();
            User = !string.IsNullOrEmpty(user) ? user.Split('@')[0] : null;

            StagingProcessor = new StagingProcessor(Environment, LoggerFactory, sharedDbHelper: SharedDbHelper, sharedConfigParser: Config);
            if (!StagingProcessor.Initialize())
            {
                Logger.LogError("Failed to initialize staging processor");
                return false;
            }

            MigrationSetupService.LoadEntityMapping(this);

            Logger.LogInformation("Customer processor initialized for environment: {Environment}", Environment);
            return true;
        }
        catch (Exception e)
        {
            Logger.LogError("Failed to initialize customer processor: {Error}", e.Message);
            return false;
        }
    }

    public string GenerateStagingLoadId(string customerCode, string db)
    {
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..6];
        return $"{db}_{customerCode}_{timestamp}_{uniqueSuffix}";
    }

    /// <summary>Read and concatenate all RC_ACCOUNT_EXTRACT files for a customer into unique (Client_Code, Client_Group) pairs.</summary>
    public void GetClientCodesFromAccountExtract(List<string> files)
    {
        try
        {
            var accountFiles = files.Where(f => StagingProcessor!.MatchFile(f).tableName == "RC_ACCOUNT_EXTRACT").ToList();

            if (accountFiles.Count == 0)
            {
                Logger.LogError("No RC_ACCOUNT_EXTRACT files found in the provided file list");
                ClientCodesTable = EmptyClientCodesTable();
                return;
            }

            var combined = StagingProcessor!.ConcatFiles(accountFiles);
            if (combined.Rows.Count == 0)
            {
                Logger.LogError("RC_ACCOUNT_EXTRACT files produced an empty DataFrame");
                ClientCodesTable = EmptyClientCodesTable();
                return;
            }

            var missing = new[] { "Client_Code", "Client_Group" }.Where(c => !combined.Columns.Contains(c)).ToList();
            if (missing.Count > 0)
            {
                Logger.LogError("RC_ACCOUNT_EXTRACT is missing expected columns: {Missing}", string.Join(", ", missing));
                ClientCodesTable = EmptyClientCodesTable();
                return;
            }

            var distinctPairs = combined.Rows.Cast<DataRow>()
                .Select(r => (Code: r["Client_Code"]?.ToString() ?? "", Group: r["Client_Group"]?.ToString() ?? ""))
                .Distinct()
                .ToList();

            var table = EmptyClientCodesTable();
            foreach (var (code, group) in distinctPairs)
            {
                var row = table.NewRow();
                row["Client_Code"] = code;
                row["Client_Group"] = group;
                table.Rows.Add(row);
            }
            ClientCodesTable = table;

            Logger.LogInformation("Extracted {Count} unique Client_Code/Client_Group pairs from {Files} RC_ACCOUNT_EXTRACT file(s)", distinctPairs.Count, accountFiles.Count);
        }
        catch (Exception e)
        {
            Logger.LogError("Error extracting client codes from RC_ACCOUNT_EXTRACT: {Error}", e.Message);
            ClientCodesTable = EmptyClientCodesTable();
        }
    }

    private static DataTable EmptyClientCodesTable()
    {
        var t = new DataTable();
        t.Columns.Add("Client_Code", typeof(string));
        t.Columns.Add("Client_Group", typeof(string));
        return t;
    }

    /// <summary>
    /// Resolve entity_id for customer_code using Client_Group as the parent entity lookup:
    /// look up the customer's Client_Group(s), find tblentity children of each group, and
    /// match a child EntityCode to customer_code. Fails hard if any step doesn't resolve.
    /// </summary>
    public bool SetEntityIdFromCustomerCode(string customerCode)
    {
        if (ClientCodesTable is null || ClientCodesTable.Rows.Count == 0)
        {
            Logger.LogError("client_codes_df is empty — call GetClientCodesFromAccountExtract before SetEntityIdFromCustomerCode for customer '{CustomerCode}'", customerCode);
            EntityId = null;
            return false;
        }

        var trimmedCode = customerCode.Trim();
        var customerRows = ClientCodesTable.Rows.Cast<DataRow>()
            .Where(r => (r["Client_Code"]?.ToString() ?? "").Trim() == trimmedCode)
            .ToList();

        if (customerRows.Count == 0)
        {
            Logger.LogError("Customer code '{CustomerCode}' not found in RC_ACCOUNT_EXTRACT data", customerCode);
            EntityId = null;
            return false;
        }

        var clientGroups = customerRows
            .Select(r => (r["Client_Group"]?.ToString() ?? "").Trim())
            .Where(g => g.Length > 0)
            .Distinct()
            .ToList();

        Logger.LogInformation("Customer '{CustomerCode}' has Client_Group(s): {Groups}", customerCode, string.Join(", ", clientGroups));

        foreach (var clientGroup in clientGroups)
        {
            try
            {
                const string query = @"
                    SELECT child.EntityCode, child.EntityID
                    FROM tblentity parent
                    JOIN tblentity child ON child.Parent_EntityID = parent.EntityID
                    WHERE parent.EntityCode = @entity_code";
                var result = Config.DbHelper!.ExecuteQuery(query, new Dictionary<string, object?> { ["entity_code"] = clientGroup });

                if (result.Rows.Count == 0)
                {
                    Logger.LogWarning("No child entities found under parent EntityCode '{ClientGroup}'", clientGroup);
                    continue;
                }

                var match = result.Rows.Cast<DataRow>()
                    .FirstOrDefault(r => (r["EntityCode"]?.ToString() ?? "").Trim() == trimmedCode);

                if (match != null)
                {
                    var entityId = Convert.ToInt32(match["EntityID"]);
                    EntityId = entityId;
                    EntityMapping[customerCode] = entityId;
                    Logger.LogInformation("Resolved entity_id={EntityId} for customer '{CustomerCode}' via Client_Group '{ClientGroup}'", entityId, customerCode, clientGroup);
                    return true;
                }

                var available = result.Rows.Cast<DataRow>().Select(r => r["EntityCode"]?.ToString());
                Logger.LogWarning("Customer code '{CustomerCode}' not found among children of '{ClientGroup}' (available: {Available})",
                    customerCode, clientGroup, string.Join(", ", available));
            }
            catch (Exception e)
            {
                Logger.LogError("Error querying entity children for Client_Group '{ClientGroup}': {Error}", clientGroup, e.Message);
            }
        }

        Logger.LogError("Failed to resolve entity_id for customer '{CustomerCode}': no matching child entity found for Client_Group(s) {Groups}",
            customerCode, string.Join(", ", clientGroups));
        EntityId = null;
        return false;
    }

    // -- Wrapper methods actually called from other services (see class-level scope note) --

    public Dictionary<string, CustomerGroup> GroupFilesByCustomer() => CustomerFileService.GroupFilesByCustomer(this);

    public Dictionary<string, bool> ValidateCustomersAgainstEntityMapping(Dictionary<string, CustomerGroup> customerGroups)
        => CustomerFileService.ValidateCustomersAgainstEntityMapping(this, customerGroups);

    public CustomerSetupResult SetupCustomerMigration(string customerCode, string db)
        => MigrationSetupService.SetupCustomerMigration(this, customerCode, db);

    public Dictionary<string, string> CreateCustomerDirectories(string customerCode, string db, string basePath, int? entityId, string? loadId, int? sessionId)
        => CustomerIoService.CreateCustomerDirectories(customerCode, db, basePath, entityId, loadId, sessionId);

    public ILogger SetupCustomerLogger(string customerCode, string db, Dictionary<string, string> customerPaths, int? entityId, string? loadId, int? sessionId)
        => CustomerIoService.SetupCustomerLogger(customerCode, db, customerPaths, entityId, loadId, sessionId);

    public void CleanupCustomerLogger(ILogger? customerLogger) => CustomerIoService.CleanupCustomerLogger(this, customerLogger);

    public bool CleanupCustomerMigration(string? loadId = null, int? sessionId = null, bool rollback = false)
        => MigrationSetupService.CleanupCustomerMigration(this, loadId, sessionId, rollback);

    public CustomerMigrationResult ProcessCustomerStaging(string customerCode, string db, List<string> files, ILogger customerLogger, Dictionary<string, string> customerPaths)
        => CustomerStagingWorkflowService.ProcessCustomerStaging(this, customerCode, db, files, customerLogger, customerPaths);

    public CustomerMigrationResult ExecuteMixedSqlMethods(string customerCode, string db, ILogger customerLogger, Dictionary<string, string> customerPaths, CustomerMigrationResult stagingResult)
        => CustomerSqlWorkflowService.ExecuteMixedSqlMethods(this, customerCode, db, customerLogger, customerPaths, stagingResult);

    public string PrintCustomerCompletionSummary(string customerCode, string db, CustomerMigrationResult result, ILogger customerLogger)
        => CustomerSummaryService.PrintCustomerCompletionSummary(customerCode, db, result, customerLogger, EntityId, CurrentLoadId, CurrentSessionId, StagingLoadId);

    public StatusUpdateResult UpdateRcAccountExtractMaStatus(ILogger customerLogger)
        => CustomerStatusWorkflowService.UpdateRcAccountExtractMaStatus(this, customerLogger);

    public StatusCheckResult CheckStatusCodesStep(string customerCode, string db, ILogger customerLogger, StatusUpdateResult? statusUpdateResult = null)
        => CustomerStatusWorkflowService.CheckStatusCodesStep(this, customerCode, db, customerLogger, statusUpdateResult);

    /// <summary>Files 1-75 via SqlClient with per-file transaction control, file 76 via SQLCMD. Preserves connections for stats extraction.</summary>
    public MixedExecutionResult ExecuteMixedSqlMethodsInternal(string exportFolderPath, ILogger customerLogger)
        => MigrationExecutionService.ExecuteMixedSqlMethodsInternal(SqlManager!, exportFolderPath, customerLogger);

    public Dictionary<string, CustomerMigrationResult> ProcessStagingToMigration(bool validateOnly = false)
        => CustomerLifecycleService.ProcessStagingToMigration(this, validateOnly);

    public void Cleanup()
    {
        if (CurrentSessionId.HasValue)
        {
            MigrationSetupService.CloseMigrationSession(this, CurrentSessionId);
        }

        StagingProcessor?.Cleanup();
        SqlManager?.Cleanup();

        if (SharedDbHelper != null)
        {
            SharedDbHelper.CloseConnections();
            Logger.LogInformation("Shared database connections closed");
        }
    }
}
