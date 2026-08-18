using System.Data;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using RcsDtMigration.Data;

namespace RcsDtMigration.Orchestration;

public class StatusMappingRow
{
    public required string SourceCode { get; set; }
    public required string NormalizedSource { get; set; }
    public required string SourceKey { get; set; }
    public required string TargetLabel { get; set; }
    public required string NormalizedTarget { get; set; }
    public required string TargetKey { get; set; }
}

/// <summary>Encapsulates MA_Status mapping, normalization, and validation logic. Ported from status_service.py.</summary>
public class StatusService
{
    private readonly DatabaseHelper? _dbHelper;

    public StatusService(DatabaseHelper? dbHelper)
    {
        _dbHelper = dbHelper;
    }

    /// <summary>Flatten account_status_codes.json (label -> [source codes]) into rows, deduping repeated source codes.</summary>
    public (List<StatusMappingRow> rows, int duplicateCodes) LoadAccountStatusMappingFrame(JsonObject statusMapping)
    {
        var rows = new List<StatusMappingRow>();
        var seenCodes = new HashSet<string>();
        var duplicateCodes = 0;

        foreach (var (label, codesNode) in statusMapping)
        {
            var codesArray = codesNode?.AsArray();
            if (codesArray is null) continue;

            var targetLabel = label.Trim();
            var normalizedTarget = NormalizeStatusLookupKey(targetLabel);

            foreach (var codeNode in codesArray)
            {
                var code = (string?)codeNode;
                if (code is null) continue;

                var normalizedCode = NormalizeStatusLookupKey(code);
                if (normalizedCode.Length == 0) continue;

                if (!seenCodes.Add(normalizedCode))
                {
                    duplicateCodes++;
                    continue;
                }

                rows.Add(new StatusMappingRow
                {
                    SourceCode = code.Trim(),
                    NormalizedSource = normalizedCode,
                    SourceKey = StatusMatchKey(normalizedCode),
                    TargetLabel = targetLabel,
                    NormalizedTarget = normalizedTarget,
                    TargetKey = StatusMatchKey(normalizedTarget),
                });
            }
        }

        return (rows, duplicateCodes);
    }

    /// <summary>
    /// Resolve every distinct RC_ACCOUNT_EXTRACT.MA_Status value to an AccountStatusID, trying a
    /// direct match against tblAccountStatus first and falling back to the mapping frame.
    /// Returns (raw_status, account_status_id) pairs ready to update, plus any status that resolved to neither.
    /// </summary>
    public (List<(string RawStatus, int AccountStatusId)> Resolution, List<string> InvalidStatuses) BuildMaStatusResolutionFrame(
        List<StatusMappingRow> mappingFrame)
    {
        if (_dbHelper is null) return (new(), new());

        var rcStatusesTable = _dbHelper.ExecuteQuery(
            "SELECT DISTINCT CAST(MA_Status AS NVARCHAR(4000)) AS raw_status FROM RC_ACCOUNT_EXTRACT WHERE MA_Status IS NOT NULL");
        if (rcStatusesTable.Rows.Count == 0) return (new(), new());

        var lookupTable = _dbHelper.ExecuteQuery(
            "SELECT AccountStatusID, CAST(AccountStatus AS NVARCHAR(4000)) AS AccountStatus FROM tblAccountStatus WHERE AccountStatus IS NOT NULL");

        var rcStatuses = rcStatusesTable.Rows.Cast<DataRow>()
            .Select(r => (r["raw_status"]?.ToString() ?? "").Trim())
            .Where(s => s.Length > 0)
            .Distinct()
            .Select(s => (RawStatus: s, StatusKey: StatusMatchKey(NormalizeStatusLookupKey(s))))
            .ToList();

        if (lookupTable.Rows.Count == 0)
        {
            var invalid = rcStatuses.Select(r => r.RawStatus).OrderBy(s => s).ToList();
            return (new(), invalid);
        }

        // Deduplicate the lookup by status_key, keeping the first match (mirrors drop_duplicates(keep='first')).
        var lookupByKey = new Dictionary<string, int>();
        foreach (DataRow row in lookupTable.Rows)
        {
            var accountStatus = (row["AccountStatus"]?.ToString() ?? "").Trim();
            if (accountStatus.Length == 0) continue;
            var key = StatusMatchKey(NormalizeStatusLookupKey(accountStatus));
            if (!lookupByKey.ContainsKey(key))
            {
                lookupByKey[key] = Convert.ToInt32(row["AccountStatusID"]);
            }
        }

        var mappingBySourceKey = mappingFrame
            .GroupBy(m => m.SourceKey)
            .ToDictionary(g => g.Key, g => g.First().TargetKey);

        var resolution = new List<(string RawStatus, int AccountStatusId)>();
        var invalidStatuses = new List<string>();

        foreach (var rc in rcStatuses)
        {
            // Direct match against tblAccountStatus takes precedence over a mapped one.
            int? resolvedId = null;
            if (lookupByKey.TryGetValue(rc.StatusKey, out var directId))
            {
                resolvedId = directId;
            }
            else if (mappingBySourceKey.TryGetValue(rc.StatusKey, out var targetKey)
                     && lookupByKey.TryGetValue(targetKey, out var mappedId))
            {
                resolvedId = mappedId;
            }

            if (resolvedId is null) invalidStatuses.Add(rc.RawStatus);
            else resolution.Add((rc.RawStatus, resolvedId.Value));
        }

        return (resolution, invalidStatuses.OrderBy(s => s).ToList());
    }

    /// <summary>Bulk-update RC_ACCOUNT_EXTRACT.MA_Status via a temp table join, in one transaction.</summary>
    public int BulkUpdateRcAccountExtractMaStatus(List<(string RawStatus, int AccountStatusId)> resolutionFrame)
    {
        if (_dbHelper is null || resolutionFrame.Count == 0) return 0;

        var connection = _dbHelper.GetConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var cmd = new SqlCommand(
                "IF OBJECT_ID('tempdb..#StatusResolution') IS NOT NULL DROP TABLE #StatusResolution", connection, transaction))
            {
                cmd.ExecuteNonQuery();
            }

            using (var cmd = new SqlCommand(
                @"CREATE TABLE #StatusResolution (
                    raw_status NVARCHAR(4000) NOT NULL,
                    account_status_id INT NOT NULL
                )", connection, transaction))
            {
                cmd.ExecuteNonQuery();
            }

            foreach (var (rawStatus, accountStatusId) in resolutionFrame)
            {
                using var cmd = new SqlCommand(
                    "INSERT INTO #StatusResolution (raw_status, account_status_id) VALUES (@raw, @id)", connection, transaction);
                cmd.Parameters.AddWithValue("@raw", rawStatus);
                cmd.Parameters.AddWithValue("@id", accountStatusId);
                cmd.ExecuteNonQuery();
            }

            int totalRowsUpdated;
            using (var cmd = new SqlCommand(
                @"UPDATE rc
                SET rc.MA_Status = t.AccountStatus
                FROM RC_ACCOUNT_EXTRACT AS rc
                INNER JOIN #StatusResolution AS sr
                    ON CAST(rc.MA_Status AS NVARCHAR(4000)) = sr.raw_status
                INNER JOIN tblAccountStatus AS t
                    ON t.AccountStatusID = sr.account_status_id
                WHERE rc.MA_Status <> t.AccountStatus", connection, transaction))
            {
                totalRowsUpdated = cmd.ExecuteNonQuery();
            }

            using (var cmd = new SqlCommand("DROP TABLE #StatusResolution", connection, transaction))
            {
                cmd.ExecuteNonQuery();
            }

            transaction.Commit();
            return totalRowsUpdated;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <summary>Every distinct MA_Status value in RC_ACCOUNT_EXTRACT that has no match in tblAccountStatus.</summary>
    public List<string> GetInvalidMaStatusesFromDb()
    {
        if (_dbHelper is null) return new();

        var rcStatuses = _dbHelper.ExecuteQuery(
            "SELECT DISTINCT CAST(MA_Status AS NVARCHAR(4000)) AS MA_Status FROM RC_ACCOUNT_EXTRACT WHERE MA_Status IS NOT NULL");
        var lookupStatuses = _dbHelper.ExecuteQuery(
            "SELECT DISTINCT CAST(AccountStatus AS NVARCHAR(4000)) AS AccountStatus FROM tblAccountStatus WHERE AccountStatus IS NOT NULL");

        if (rcStatuses.Rows.Count == 0 || !rcStatuses.Columns.Contains("MA_Status")) return new();

        var rcValues = rcStatuses.Rows.Cast<DataRow>()
            .Select(r => (r["MA_Status"]?.ToString() ?? "").Trim())
            .Where(v => v.Length > 0)
            .ToList();

        if (lookupStatuses.Rows.Count == 0 || !lookupStatuses.Columns.Contains("AccountStatus"))
        {
            return rcValues.Distinct().ToList();
        }

        var lookupKeys = new HashSet<string>(
            lookupStatuses.Rows.Cast<DataRow>()
                .Select(r => (r["AccountStatus"]?.ToString() ?? "").Trim())
                .Where(v => v.Length > 0)
                .Select(v => StatusMatchKey(NormalizeStatusLookupKey(v))));

        return rcValues
            .Where(v => !lookupKeys.Contains(StatusMatchKey(NormalizeStatusLookupKey(v))))
            .Distinct()
            .ToList();
    }

    public static string StatusMatchKey(string value) => Regex.Replace(value.ToUpperInvariant(), "[^A-Z0-9]+", "");

    public static string NormalizeStatusLookupKey(string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        normalized = normalized.Replace("â€“", "-").Replace("â€”", "-").Replace("�", "-")
            .Replace("Â", " ").Replace("–", "-").Replace("—", "-").Replace(" ", " ");
        normalized = Regex.Replace(normalized, "�+", "-");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
        return normalized;
    }
}
