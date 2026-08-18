using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Orchestration;

/// <summary>Handles customer-specific filesystem and logger setup/cleanup. Ported from services/io/customer_io_service.py.</summary>
public class CustomerIoService
{
    public Dictionary<string, string> CreateCustomerDirectories(
        string customerCode, string db, string basePath, int? entityId, string? loadId, int? sessionId)
    {
        var currentDate = DateTime.Now.ToString("yyyy-MM-dd");
        var datePath = Path.Combine(basePath, currentDate);

        var customerFolderName = entityId.HasValue && !string.IsNullOrEmpty(loadId) && sessionId.HasValue
            ? $"{db}_{customerCode}-{entityId}-{loadId}-{sessionId}"
            : $"{db}_{customerCode}";

        var customerPath = Path.Combine(datePath, customerFolderName);

        var paths = new Dictionary<string, string>
        {
            ["date_root"] = datePath,
            ["customer_root"] = customerPath,
            ["processed"] = Path.Combine(customerPath, "Processed"),
            ["no_data"] = Path.Combine(customerPath, "No_Data"),
            ["errors"] = Path.Combine(customerPath, "Errors"),
            ["reports"] = Path.Combine(customerPath, "Reports"),
            ["executed_queries"] = Path.Combine(customerPath, "Executed Queries"),
        };

        foreach (var path in paths.Values) Directory.CreateDirectory(path);

        return paths;
    }

    public ILogger SetupCustomerLogger(
        string customerCode, string db, Dictionary<string, string> customerPaths,
        int? entityId, string? loadId, int? sessionId)
    {
        var currentDate = DateTime.Now.ToString("yyyy-MM-dd");
        var logFilename = $"processing_log_{db}_{customerCode}_{entityId}_{loadId}_{sessionId}.log";
        var logPath = Path.Combine(customerPaths["customer_root"], logFilename);

        var customerLogger = new CustomerFileLogger(logPath);

        customerLogger.LogInformation("=== PROCESSING LOG FOR CUSTOMER [{Db}] {CustomerCode} ===", db, customerCode);
        customerLogger.LogInformation("Processing Date: {Date}", currentDate);
        customerLogger.LogInformation("DB: {Db}", db);
        customerLogger.LogInformation("Entity ID: {EntityId}", entityId);
        customerLogger.LogInformation("Migration LoadID: {LoadId}", loadId);
        customerLogger.LogInformation("Migration SessionID: {SessionId}", sessionId);
        customerLogger.LogInformation("Log file: {LogPath}", logPath);
        customerLogger.LogInformation("{Divider}", new string('=', 60));

        return customerLogger;
    }

    public void CleanupCustomerLogger(CustomerProcessor processor, ILogger? customerLogger)
    {
        if (customerLogger is null) return;
        try
        {
            if (customerLogger is IDisposable disposable) disposable.Dispose();
            processor.Logger.LogDebug("Successfully cleaned up customer logger");
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error cleaning up customer logger: {Error}", e.Message);
        }
    }
}
