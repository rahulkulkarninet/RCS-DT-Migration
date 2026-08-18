using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Orchestration;

/// <summary>Handles customer file grouping, validation, and post-processing moves. Ported from services/io/customer_file_service.py.</summary>
public class CustomerFileService
{
    public (string? db, string? customerCode) ExtractCustomerCodeFromFilename(CustomerProcessor processor, string filename)
    {
        try
        {
            var parts = Path.GetFileNameWithoutExtension(filename).Split('_');
            if (parts.Length >= 2)
            {
                return (parts[0], parts[1]);
            }
            processor.Logger.LogWarning("Cannot extract db/customer code from filename: {Filename}", filename);
            return (null, null);
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error extracting db/customer code from {Filename}: {Error}", filename, e.Message);
            return (null, null);
        }
    }

    public Dictionary<string, CustomerGroup> GroupFilesByCustomer(CustomerProcessor processor)
    {
        var stagingFiles = processor.StagingProcessor!.GetStagingFiles();
        var customerGroups = new Dictionary<string, CustomerGroup>();
        var unknownCustomers = new List<string>();

        foreach (var filePath in stagingFiles)
        {
            var filename = Path.GetFileName(filePath);
            var (db, customerCode) = ExtractCustomerCodeFromFilename(processor, filename);

            if (customerCode != null)
            {
                if (!customerGroups.TryGetValue(customerCode, out var group))
                {
                    group = new CustomerGroup();
                    customerGroups[customerCode] = group;
                }
                group.Db = db;
                group.Files.Add(filePath);
            }
            else
            {
                unknownCustomers.Add(filename);
            }
        }

        if (unknownCustomers.Count > 0)
        {
            processor.Logger.LogWarning("Files with unknown customer codes: {Files}", string.Join(", ", unknownCustomers));
        }

        processor.Logger.LogInformation("Found files for {Count} customers", customerGroups.Count);
        foreach (var (customerCode, info) in customerGroups)
        {
            processor.Logger.LogInformation("  [{Db}] {CustomerCode}: {Count} files", info.Db, customerCode, info.Files.Count);
        }

        return customerGroups;
    }

    public Dictionary<string, bool> ValidateCustomersAgainstEntityMapping(
        CustomerProcessor processor, Dictionary<string, CustomerGroup> customerGroups)
    {
        var validationResults = new Dictionary<string, bool>();

        foreach (var (customerCode, info) in customerGroups)
        {
            var isValid = processor.EntityMapping.ContainsKey(customerCode);
            validationResults[customerCode] = isValid;

            if (isValid)
            {
                processor.Logger.LogInformation("[SUCCESS] [{Db}] Customer {CustomerCode} validated (Entity ID: {EntityId})",
                    info.Db, customerCode, processor.EntityMapping[customerCode]);
            }
            else
            {
                processor.Logger.LogError("[{Db}] Customer {CustomerCode} NOT FOUND in entity mapping", info.Db, customerCode);
            }
        }

        return validationResults;
    }

    public FileValidationResult ValidateCustomerFiles(CustomerProcessor processor, string customerCode, string db, List<string> files)
    {
        var result = new FileValidationResult();

        foreach (var filePath in files)
        {
            try
            {
                var (_, tableName, _) = processor.StagingProcessor!.MatchFile(filePath);

                if (tableName != null)
                {
                    result.ValidFiles.Add(filePath);
                    if (!result.ValidTables.Contains(tableName)) result.ValidTables.Add(tableName);

                    try
                    {
                        var rowCount = File.ReadLines(filePath).Count() - 1;
                        result.TotalExpectedRows += Math.Max(0, rowCount);
                    }
                    catch { /* best effort row count */ }
                }
                else
                {
                    result.InvalidFiles.Add(filePath);
                }
            }
            catch (Exception e)
            {
                result.InvalidFiles.Add(filePath);
                processor.Logger.LogWarning("File validation failed for {File}: {Error}", filePath, e.Message);
            }
        }

        return result;
    }

    public void MoveFilesToCustomerFolder(
        CustomerProcessor processor, List<string> files, bool success,
        long rowsProcessed = 0, Dictionary<string, string>? customerPaths = null, string errorMessage = "")
    {
        if (customerPaths is null)
        {
            processor.Logger.LogError("Customer paths not provided for file movement");
            return;
        }

        foreach (var filePath in files)
        {
            try
            {
                var fileName = Path.GetFileName(filePath);

                if (success && rowsProcessed > 0)
                {
                    var destination = Path.Combine(customerPaths["processed"], fileName);
                    File.Move(filePath, destination, overwrite: true);
                    processor.Logger.LogInformation("Moved {File} to {Dest}", fileName, customerPaths["processed"]);
                }
                else if (rowsProcessed == 0)
                {
                    var destination = Path.Combine(customerPaths["no_data"], fileName);
                    File.Move(filePath, destination, overwrite: true);
                    processor.Logger.LogWarning("Moved no-data file {File} to {Dest}", fileName, customerPaths["no_data"]);
                }
                else
                {
                    var destination = Path.Combine(customerPaths["errors"], fileName);
                    File.Move(filePath, destination, overwrite: true);
                    processor.Logger.LogError("Moved error file {File} to {Dest}", fileName, customerPaths["errors"]);
                }
            }
            catch (Exception e)
            {
                processor.Logger.LogError("Failed to move {File}: {Error}", filePath, e.Message);
            }
        }
    }
}
