using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RcsDtMigration.Models;

namespace RcsDtMigration.Orchestration;

/// <summary>
/// Coordinates status normalization/update and status code checks. Ported from
/// services/workflows/customer_status_workflow_service.py — only the two methods with real
/// logic; the rest of that file was a 1-line pass-through to StatusService, called only from
/// dead CustomerProcessor wrapper methods, so callers here go straight to StatusService instead.
/// </summary>
public class CustomerStatusWorkflowService
{
    public StatusUpdateResult UpdateRcAccountExtractMaStatus(CustomerProcessor processor, ILogger customerLogger)
    {
        var mappingFilePath = Path.Combine(AppContext.BaseDirectory, "variables", "account_status_codes.json");

        var result = new StatusUpdateResult
        {
            Success = false,
            MappingFile = mappingFilePath,
            InvalidStatuses = new List<string>(),
        };

        try
        {
            if (!File.Exists(mappingFilePath))
            {
                result.Error = $"Mapping file not found: {mappingFilePath}";
                customerLogger.LogError("{Error}", result.Error);
                return result;
            }

            var statusMapping = JsonNode.Parse(File.ReadAllText(mappingFilePath))?.AsObject();
            if (statusMapping is null)
            {
                result.Error = "account_status_codes.json must contain a JSON object";
                customerLogger.LogError("{Error}", result.Error);
                return result;
            }

            var statusService = processor.StatusService!;
            var (mappingFrame, duplicateCodes) = statusService.LoadAccountStatusMappingFrame(statusMapping);
            result.TotalCodesLoaded = mappingFrame.Count;
            result.DuplicateCodesSkipped = duplicateCodes;

            if (mappingFrame.Count == 0)
            {
                customerLogger.LogWarning("No status codes found in mapping file; nothing to update");
                result.Success = true;
                result.StatusMessage = "No status codes found in mapping file.";
                return result;
            }

            var (resolutionFrame, _) = statusService.BuildMaStatusResolutionFrame(mappingFrame);
            var rowsUpdated = statusService.BulkUpdateRcAccountExtractMaStatus(resolutionFrame);
            var dbInvalidStatuses = statusService.GetInvalidMaStatusesFromDb();

            result.ResolvedStatuses = resolutionFrame.Count;
            result.RowsUpdated = rowsUpdated;
            result.InvalidStatuses = dbInvalidStatuses;
            result.StatusMessage = dbInvalidStatuses.Count > 0
                ? $"Invalid status codes found: {string.Join(", ", dbInvalidStatuses)}"
                : "All status codes are valid.";
            result.Success = true;

            customerLogger.LogInformation(
                "Updated RC_ACCOUNT_EXTRACT.MA_Status using account_status_codes.json: {Rows} rows updated, {Codes} codes loaded, {Dupes} duplicate code entries skipped",
                rowsUpdated, mappingFrame.Count, duplicateCodes);

            if (dbInvalidStatuses.Count > 0)
            {
                customerLogger.LogWarning("Unresolved MA_Status values after normalization: {Statuses}", string.Join(", ", dbInvalidStatuses));
            }

            return result;
        }
        catch (Exception e)
        {
            result.Error = e.Message;
            customerLogger.LogError("Failed to update RC_ACCOUNT_EXTRACT.MA_Status: {Error}", e.Message);
            return result;
        }
    }

    public StatusCheckResult CheckStatusCodesStep(
        CustomerProcessor processor, string customerCode, string db, ILogger customerLogger,
        StatusUpdateResult? statusUpdateResult = null)
    {
        customerLogger.LogInformation("Step 3: Checking status codes...");

        var statusMessage = "All status codes are valid.";
        var invalidStatuses = new List<string>();

        if (processor.SqlManager != null)
        {
            var checkResult = processor.SqlManager.CheckStatusCodes();
            statusMessage = checkResult.StatusMessage;
            invalidStatuses = checkResult.InvalidStatuses;
        }
        else if (statusUpdateResult is null)
        {
            invalidStatuses = processor.StatusService!.GetInvalidMaStatusesFromDb();
            if (invalidStatuses.Count > 0)
            {
                statusMessage = $"Invalid status codes found: {string.Join(", ", invalidStatuses)}";
            }
        }

        if (statusUpdateResult != null)
        {
            var mappedInvalid = statusUpdateResult.InvalidStatuses ?? new List<string>();
            invalidStatuses = invalidStatuses.Union(mappedInvalid).OrderBy(s => s).ToList();
            statusMessage = invalidStatuses.Count > 0
                ? $"Invalid status codes found: {string.Join(", ", invalidStatuses)}"
                : "All status codes are valid.";
        }

        customerLogger.LogInformation("Status check result: {Message}", statusMessage);

        if (invalidStatuses.Count > 0)
        {
            customerLogger.LogWarning(
                "Found {Count} status code(s) not present in target lookup. Auto-insert of missing statuses has been removed and will be skipped.",
                invalidStatuses.Count);
        }

        return new StatusCheckResult { StatusMessage = statusMessage, InvalidStatuses = invalidStatuses };
    }
}
