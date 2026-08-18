using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using RcsDtMigration.Common;
using RcsDtMigration.Configuration;
using RcsDtMigration.Models;

namespace RcsDtMigration.SqlMigration;

/// <summary>
/// Manage SQL migration files with variable replacement and sequenced execution.
/// Ported from DT_query_processor.py's SQLMigrationManager.
///
/// Scope note: tracing the only real caller (services/execution/migration_execution_service.py
/// and services/workflows/customer_sql_workflow_service.py) showed several Python methods are
/// dead code, never invoked in production: _execute_with_sqlalchemy (superseded by the
/// per-file-transaction pyodbc path merged into ExecuteWithSqlClient below), the master-file
/// sqlcmd-transaction path (the only caller always passes use_master_file=False),
/// execute_sql_files_from_export/execute_exported_sql_files (unused wrapper methods), and
/// extract_migration_stats (calls two methods, create_migration_stats_dataframe and
/// save_migration_stats_to_database, that are not defined anywhere in the Python codebase).
/// None of these were ported. debug_master_file_syntax, _debug_individual_sql_file,
/// validate_individual_sql_files and fix_sql_file_syntax_issues were also skipped: one-off
/// troubleshooting tools (one hardcodes "error at line 7095"), not part of the migration flow.
/// </summary>
public class SqlMigrationManager : IDisposable
{
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;

    public string Environment { get; }
    public int? LoadId { get; }
    public int? SessionId { get; }
    public int? EntityId { get; }
    public string? User { get; }
    public string? CustomerCode { get; }
    public string? DbName { get; }
    public string? RunId { get; }
    public int? ResumeLoadId { get; }

    public ConfigParser Config { get; }
    private readonly bool _ownsConfig;

    public OrderedDictionary<string, SqlFileInfo> SqlFiles { get; private set; } = new();
    private string? _sqlBasePath;
    private readonly Dictionary<string, object?> _metafieldVariables;
    private bool _warnedNoLoadId;

    private static readonly Regex VariablePattern = new(@"\{\{(\w+)\}\}", RegexOptions.Compiled);

    public const string ProgressTable = "DT_Migration_SQLProgress";

    public SqlMigrationManager(
        string environment, ILoggerFactory loggerFactory,
        int? loadId = null, int? sessionId = null, int? entityId = null, string? user = null,
        RcsDtMigration.Data.DatabaseHelper? sharedDbHelper = null, ConfigParser? sharedConfigParser = null,
        string? customerCode = null, string? dbName = null, string? runId = null,
        int? resumeLoadId = null)
    {
        Environment = environment;
        LoadId = loadId;
        SessionId = sessionId;
        EntityId = entityId;
        User = user;
        CustomerCode = customerCode;
        DbName = dbName;
        RunId = runId;
        ResumeLoadId = resumeLoadId;

        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<SqlMigrationManager>();

        if (sharedConfigParser != null)
        {
            _logger.LogInformation("Using shared config parser for SQL Migration Manager");
            Config = sharedConfigParser;
            _ownsConfig = false;
            if (!Config.DatabaseVarsResolved)
            {
                _logger.LogInformation("Ensuring database variables are resolved with shared connection...");
                Config.ResolveDatabaseVars();
            }
        }
        else
        {
            _logger.LogInformation("Creating new config parser for SQL Migration Manager");
            Config = new ConfigParser(environment, loggerFactory, sharedDbHelper: sharedDbHelper);
            Config.LoadConfigs();
            _ownsConfig = true;

            if (sharedDbHelper is null)
            {
                if (Config.InitDatabase()) Config.ResolveDatabaseVars();
            }
            else
            {
                Config.ResolveDatabaseVars();
            }
        }

        ValidateDatabaseVariables();
        _metafieldVariables = Config.GetCategoryVariables("metafield_variables");
    }

    public bool Initialize()
    {
        try
        {
            var sqlPath = Config.GetVariable("SQL_PATH", "path") as string;
            if (string.IsNullOrEmpty(sqlPath))
            {
                sqlPath = Path.Combine(AppContext.BaseDirectory, "SQL");
            }
            _sqlBasePath = sqlPath;

            var migrationQueriesPath = Path.Combine(_sqlBasePath, "Migration queries");
            if (!Directory.Exists(migrationQueriesPath))
            {
                _logger.LogError("Migration queries path not found: {Path}", migrationQueriesPath);
                return false;
            }
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError("Failed to initialize SQL migration manager: {Error}", e.Message);
            return false;
        }
    }

    private void ValidateDatabaseVariables()
    {
        try
        {
            var lookupVars = Config.GetCategoryVariables("lookup_variables");
            var metafieldVars = Config.GetCategoryVariables("metafield_variables");
            var vwhostVars = Config.GetCategoryVariables("vwHost");
            var totalDbVars = lookupVars.Count + metafieldVars.Count + vwhostVars.Count;

            if (totalDbVars == 0)
            {
                _logger.LogWarning("No database variables resolved - this may cause missing variable warnings");
                _logger.LogWarning("Attempting to resolve database variables now...");

                if (Config.DbHelper != null)
                {
                    Config.ResolveDatabaseVars();
                    totalDbVars = Config.GetCategoryVariables("lookup_variables").Count
                        + Config.GetCategoryVariables("metafield_variables").Count
                        + Config.GetCategoryVariables("vwHost").Count;

                    if (totalDbVars > 0) _logger.LogInformation("Successfully resolved {Count} database variables", totalDbVars);
                    else _logger.LogError("Still no database variables after forced resolution");
                }
                else
                {
                    _logger.LogError("No database helper available for variable resolution");
                }
            }
            else
            {
                _logger.LogInformation("Database variables validation passed: {Count} variables resolved", totalDbVars);
            }
        }
        catch (Exception e)
        {
            _logger.LogError("Error validating database variables: {Error}", e.Message);
        }
    }

    /// <summary>Fallback check for RC Debts with invalid status codes.</summary>
    public StatusCheckResult CheckStatusCodes()
    {
        _logger.LogInformation("Checking RC Debts with invalid status codes...");
        try
        {
            var dbHelper = Config.DbHelper ?? throw new InvalidOperationException("Shared database connection not available");

            var rcStatuses = dbHelper.ExecuteQuery(
                "SELECT DISTINCT CAST(MA_Status AS NVARCHAR(4000)) AS MA_Status FROM RC_ACCOUNT_EXTRACT WHERE MA_Status IS NOT NULL");
            var lookupStatuses = dbHelper.ExecuteQuery(
                "SELECT DISTINCT CAST(AccountStatus AS NVARCHAR(4000)) AS AccountStatus FROM tblAccountStatus WHERE AccountStatus IS NOT NULL");

            if (rcStatuses.Rows.Count == 0)
            {
                return new StatusCheckResult { StatusMessage = "All status codes are valid.", InvalidStatuses = new List<string>() };
            }

            var rcValues = rcStatuses.Rows.Cast<DataRow>()
                .Select(r => (r["MA_Status"]?.ToString() ?? "").Trim())
                .Where(v => v.Length > 0)
                .Distinct()
                .ToList();

            List<string> invalidStatuses;
            if (lookupStatuses.Rows.Count == 0)
            {
                invalidStatuses = rcValues;
            }
            else
            {
                var lookupKeys = new HashSet<string>(
                    lookupStatuses.Rows.Cast<DataRow>()
                        .Select(r => (r["AccountStatus"]?.ToString() ?? "").Trim())
                        .Where(v => v.Length > 0)
                        .Select(v => StatusMatchKey(NormalizeStatusLookup(v))));

                invalidStatuses = rcValues
                    .Where(v => !lookupKeys.Contains(StatusMatchKey(NormalizeStatusLookup(v))))
                    .ToList();
            }

            if (invalidStatuses.Count > 0)
            {
                _logger.LogWarning("Found invalid status codes: {Statuses}", string.Join(", ", invalidStatuses));
                return new StatusCheckResult
                {
                    StatusMessage = $"Invalid status codes found: {string.Join(", ", invalidStatuses)}",
                    InvalidStatuses = invalidStatuses,
                };
            }

            return new StatusCheckResult { StatusMessage = "All status codes are valid.", InvalidStatuses = new List<string>() };
        }
        catch (Exception e)
        {
            _logger.LogWarning("Error checking status codes: {Error}", e.Message);
            return new StatusCheckResult { StatusMessage = $"Error checking status codes: {e.Message}", InvalidStatuses = new List<string>() };
        }
    }

    private static string NormalizeStatusLookup(string value)
    {
        var s = value.Trim().ToUpperInvariant();
        s = s.Replace("â€“", "-").Replace("â€”", "-").Replace("�", "-")
             .Replace("Â", " ").Replace("–", "-").Replace("—", "-").Replace(" ", " ");
        s = Regex.Replace(s, "�+", "-");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    private static string StatusMatchKey(string value) => Regex.Replace(value.ToUpperInvariant(), "[^A-Z0-9]+", "");

    /// <summary>Scan the Migration queries folder and organize SQL files by sequence.</summary>
    public OrderedDictionary<string, SqlFileInfo> ScanSqlFiles()
    {
        var migrationPath = Path.Combine(_sqlBasePath!, "Migration queries");
        var sqlFiles = new OrderedDictionary<string, SqlFileInfo>();
        var subfolderOrder = new[] { "Direct", "Loop", "Metavalue_AccountSpecifics" };

        foreach (var subfolder in subfolderOrder)
        {
            var subfolderPath = Path.Combine(migrationPath, subfolder);
            if (!Directory.Exists(subfolderPath))
            {
                _logger.LogWarning("Subfolder not found: {Subfolder}", subfolder);
                continue;
            }

            var sqlFilePaths = Directory.GetFiles(subfolderPath, "*.sql").OrderBy(p => p, StringComparer.Ordinal);

            foreach (var filePath in sqlFilePaths)
            {
                try
                {
                    var filename = Path.GetFileNameWithoutExtension(filePath);
                    var sequenceInfo = ParseFilename(filename);
                    if (sequenceInfo is null)
                    {
                        _logger.LogWarning("Could not parse filename: {Filename}", filename);
                        continue;
                    }

                    var (sequenceNum, tableName) = sequenceInfo.Value;
                    var content = File.ReadAllText(filePath, Encoding.UTF8);

                    if (subfolder == "Loop" && sequenceNum is 6 or 7 or 8)
                    {
                        GenerateLoopFiles(sqlFiles, sequenceNum, tableName, content, subfolder, filePath);
                    }
                    else if (subfolder == "Metavalue_AccountSpecifics")
                    {
                        ProcessMetavalueFile(sqlFiles, sequenceNum, tableName, content, subfolder, filePath);
                    }
                    else
                    {
                        var sequenceKey = $"{sequenceNum:D2}.{tableName}";
                        sqlFiles[sequenceKey] = new SqlFileInfo
                        {
                            Sequence = sequenceNum,
                            TableName = tableName,
                            Subfolder = subfolder,
                            Filename = filename,
                            Path = filePath,
                            Content = content,
                            VariablesFound = ExtractVariables(content),
                        };
                    }
                }
                catch (Exception e)
                {
                    _logger.LogError("Error processing file {File}: {Error}", filePath, e.Message);
                }
            }
        }

        SqlFiles = sqlFiles;
        _logger.LogInformation("Found {Count} SQL files (including generated variants) across {Subfolders} subfolders", sqlFiles.Count, subfolderOrder.Length);
        return sqlFiles;
    }

    /// <summary>Generate one file per metafield variable for Loop sequences 6-8 (e.g. 06.tblentity_AccountSpecifics_MIMO).</summary>
    private void GenerateLoopFiles(OrderedDictionary<string, SqlFileInfo> sqlFiles, int sequenceNum, string tableName,
        string content, string subfolder, string originalPath)
    {
        foreach (var (metafieldName, metafieldValue) in _metafieldVariables)
        {
            if (metafieldValue is null) continue;

            var newTableName = $"{tableName}_{metafieldName}";
            var sequenceKey = $"{sequenceNum:D2}.{newTableName}";
            var modifiedContent = content.Replace("{{AccountSpecificsGroupID}}", Convert.ToString(metafieldValue, CultureInfo.InvariantCulture));

            sqlFiles[sequenceKey] = new SqlFileInfo
            {
                Sequence = sequenceNum,
                TableName = newTableName,
                Subfolder = subfolder,
                Filename = $"{sequenceNum:D2}.{newTableName}",
                Path = originalPath,
                Content = modifiedContent,
                VariablesFound = ExtractVariables(modifiedContent),
                MetafieldVariant = metafieldName,
                MetafieldValue = metafieldValue,
                OriginalTableName = tableName,
            };
        }
    }

    /// <summary>Replace {{AccountSpecificsGroupID_[metafield]}} in Metavalue_AccountSpecifics files based on the filename.</summary>
    private void ProcessMetavalueFile(OrderedDictionary<string, SqlFileInfo> sqlFiles, int sequenceNum, string tableName,
        string content, string subfolder, string filePath)
    {
        var sequenceKey = $"{sequenceNum:D2}.{tableName}";

        string? metafieldName = null;
        foreach (var fieldName in _metafieldVariables.Keys)
        {
            if (tableName.Contains(fieldName, StringComparison.OrdinalIgnoreCase))
            {
                metafieldName = fieldName;
                break;
            }
        }

        var modifiedContent = content;
        if (metafieldName != null && _metafieldVariables.TryGetValue(metafieldName, out var metafieldValue))
        {
            var patternToReplace = $"{{{{AccountSpecificsGroupID_{metafieldName}}}}}";
            if (modifiedContent.Contains(patternToReplace))
            {
                modifiedContent = modifiedContent.Replace(patternToReplace, Convert.ToString(metafieldValue, CultureInfo.InvariantCulture));
                _logger.LogDebug("Replaced {Pattern} with {Value} in {Key}", patternToReplace, metafieldValue, sequenceKey);
            }
        }

        sqlFiles[sequenceKey] = new SqlFileInfo
        {
            Sequence = sequenceNum,
            TableName = tableName,
            Subfolder = subfolder,
            Filename = $"{sequenceNum:D2}.{tableName}",
            Path = filePath,
            Content = modifiedContent,
            VariablesFound = ExtractVariables(modifiedContent),
            MetafieldMatched = metafieldName,
        };
    }

    /// <summary>Parse '01.tblaccount' -> (1, 'tblaccount'); files with no leading sequence number sort last (999).</summary>
    private static (int sequence, string tableName)? ParseFilename(string filename)
    {
        try
        {
            if (filename.Contains('.') && char.IsDigit(filename[0]))
            {
                var idx = filename.IndexOf('.');
                var sequenceNum = int.Parse(filename[..idx]);
                var tableName = filename[(idx + 1)..];
                return (sequenceNum, tableName);
            }
            return (999, filename);
        }
        catch
        {
            return null;
        }
    }

    public List<string> ExtractVariables(string sqlContent)
        => VariablePattern.Matches(sqlContent).Select(m => m.Groups[1].Value).ToList();

    public object? GetVariableValue(string variableName)
    {
        if (variableName == "LoadID") return LoadId;
        if (variableName == "CurrentSessionID") return SessionId;
        if (variableName == "EntityID") return EntityId;
        if (variableName == "ClientCode") return CustomerCode;

        if (variableName.StartsWith("AccountSpecificsGroupID_"))
        {
            var metafieldName = variableName.Replace("AccountSpecificsGroupID_", "");
            if (_metafieldVariables.TryGetValue(metafieldName, out var v1) && v1 != null) return v1;
            if (_metafieldVariables.TryGetValue(metafieldName.ToUpperInvariant(), out var v2) && v2 != null) return v2;

            _logger.LogWarning("Metafield variable not found: {Name} (also tried: {Upper})", metafieldName, metafieldName.ToUpperInvariant());
            return null;
        }

        var value = Config.GetVariable(variableName);
        if (value != null) return value;

        _logger.LogWarning("Variable not found: {Name}", variableName);
        return null;
    }

    public string ReplaceVariablesInSql(string sqlContent)
    {
        return VariablePattern.Replace(sqlContent, match =>
        {
            var varName = match.Groups[1].Value;
            var value = GetVariableValue(varName);

            if (value is string s)
            {
                if (s.StartsWith('\'') && s.EndsWith('\'')) return s;
                var upper = s.ToUpperInvariant();
                if (upper.Contains("NULL") || upper.Contains("GETDATE()") || upper.Contains("NEWID()")) return s;
                return $"'{s}'";
            }
            if (value is null) return "NULL";
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        });
    }

    public OrderedDictionary<string, SqlFileInfo> GetSqlFilesInRange(int? startSeq = null, int? endSeq = null)
    {
        if (SqlFiles.Count == 0) ScanSqlFiles();

        var filtered = new OrderedDictionary<string, SqlFileInfo>();
        foreach (var (key, info) in SqlFiles)
        {
            if (startSeq.HasValue && info.Sequence < startSeq.Value) continue;
            if (endSeq.HasValue && info.Sequence > endSeq.Value) continue;
            filtered[key] = info;
        }
        return filtered;
    }

    /// <summary>Prepare SQL files for execution with variable replacement.</summary>
    public OrderedDictionary<string, SqlFileInfo> PrepareSqlForExecution((int start, int end)? sequenceRange = null)
    {
        var filesToProcess = sequenceRange.HasValue
            ? GetSqlFilesInRange(sequenceRange.Value.start, sequenceRange.Value.end)
            : ScanSqlFiles();

        var prepared = new OrderedDictionary<string, SqlFileInfo>();
        foreach (var (key, fileInfo) in filesToProcess)
        {
            try
            {
                var processedContent = ReplaceVariablesInSql(fileInfo.Content);
                var remainingVars = ExtractVariables(processedContent);

                fileInfo.ProcessedContent = processedContent;
                fileInfo.VariablesReplaced = fileInfo.VariablesFound.Count - remainingVars.Count;
                fileInfo.VariablesRemaining = remainingVars.Count;
                fileInfo.ReadyForExecution = remainingVars.Count == 0;
                prepared[key] = fileInfo;

                if (remainingVars.Count > 0)
                {
                    _logger.LogWarning("Unresolved variables in {Key}: {Vars}", key, string.Join(", ", remainingVars));
                }
            }
            catch (Exception e)
            {
                _logger.LogError("Error preparing SQL for {Key}: {Error}", key, e.Message);
                fileInfo.ProcessedContent = fileInfo.Content;
                fileInfo.PrepareError = e.Message;
                fileInfo.ReadyForExecution = false;
                prepared[key] = fileInfo;
            }
        }
        return prepared;
    }

    /// <summary>Export prepared SQL files to a single folder in sequential order, plus a :r-command master file.</summary>
    public SqlExportResult ExportPreparedSql(OrderedDictionary<string, SqlFileInfo> preparedSql, string exportPath)
    {
        Directory.CreateDirectory(exportPath);
        var exportedFiles = new List<string>();
        var exportErrors = new List<string>();
        string? masterFilePath = null;

        try
        {
            _logger.LogInformation("Exporting {Count} SQL files to single folder: {Folder}", preparedSql.Count, exportPath);

            foreach (var (key, sqlInfo) in preparedSql)
            {
                try
                {
                    var filename = $"{sqlInfo.Sequence:D3}.{sqlInfo.TableName}_READY.sql";
                    var filePath = Path.Combine(exportPath, filename);

                    var headerLines = new List<string>
                    {
                        "-- SQL Migration File",
                        $"-- Sequence: {sqlInfo.Sequence}",
                        $"-- Table: {sqlInfo.TableName}",
                        $"-- Original Subfolder: {sqlInfo.Subfolder}",
                        $"-- Export Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                        $"-- LoadID: {LoadId}",
                        $"-- SessionID: {SessionId}",
                        $"-- EntityID: {EntityId}",
                        $"-- Environment: {Environment}",
                        "-- " + new string('=', 60),
                        "",
                    };

                    var sqlContent = sqlInfo.ProcessedContent ?? sqlInfo.Content;
                    if (string.IsNullOrEmpty(sqlContent))
                    {
                        _logger.LogWarning("No SQL content found for {Key}", key);
                        sqlContent = $"-- No SQL content available for {sqlInfo.TableName}\n-- This is a placeholder\n";
                    }

                    File.WriteAllText(filePath, string.Join("\n", headerLines) + sqlContent, new UTF8Encoding(false));
                    exportedFiles.Add(filePath);
                }
                catch (Exception e)
                {
                    var errorMsg = $"Failed to export {key}: {e.Message}";
                    exportErrors.Add(errorMsg);
                    _logger.LogError("{Error}", errorMsg);
                }
            }

            masterFilePath = CreateMasterExecutionFile(exportPath, exportedFiles);

            _logger.LogInformation("Successfully exported {Count} SQL files", exportedFiles.Count);
            if (masterFilePath != null) _logger.LogInformation("Created master execution file using :r commands: {Path}", masterFilePath);
            if (exportErrors.Count > 0)
            {
                _logger.LogWarning("Export errors ({Count}):", exportErrors.Count);
                foreach (var error in exportErrors) _logger.LogWarning("  {Error}", error);
            }

            return new SqlExportResult
            {
                ExportedFiles = exportedFiles,
                MasterFile = masterFilePath,
                ExportErrors = exportErrors,
                TotalExported = exportedFiles.Count,
                ExportSuccess = exportErrors.Count == 0,
            };
        }
        catch (Exception e)
        {
            _logger.LogError("Critical error during SQL export: {Error}", e.Message);
            exportErrors.Add(e.Message);
            return new SqlExportResult
            {
                ExportedFiles = exportedFiles,
                MasterFile = masterFilePath,
                ExportErrors = exportErrors,
                TotalExported = exportedFiles.Count,
                ExportSuccess = false,
            };
        }
    }

    private string BuildMasterFileContent(List<(int seq, string filePath, string filename)> fileInfoList)
    {
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var totalFiles = fileInfoList.Count;

        var fileList = string.Join("\n", fileInfoList.Select((f, i) => $"    {i + 1,2}. Sequence {f.seq:D3}: {Path.GetFileName(f.filePath)}"));

        var executionCommands = new List<string>();
        for (int i = 0; i < fileInfoList.Count; i++)
        {
            var (seq, filePath, filename) = fileInfoList[i];
            var fullPath = Path.GetFullPath(filePath);
            var escapedPath = fullPath.Replace("\"", "\"\"");

            executionCommands.Add($@"-- ========================================
-- File {i + 1}/{totalFiles}: {filename} (Sequence {seq:D3})
-- ========================================
SET @CurrentFileNum = {i + 1};
SET @CurrentFile = '{filename}';
SET @FileStartTime = GETDATE();

PRINT 'Executing file ' + CAST(@CurrentFileNum AS VARCHAR(10)) + '/' + CAST(@TotalFiles AS VARCHAR(10)) + ': ' + @CurrentFile;

-- Execute SQL file within transaction
:r ""{escapedPath}""

-- Check for errors after file execution
IF @@ERROR <> 0
BEGIN
    PRINT 'ERROR: File execution failed for ' + @CurrentFile;
    ROLLBACK TRANSACTION;
    RAISERROR('Transaction rolled back due to error in file execution', 16, 1);
    RETURN;
END

SET @FileEndTime = GETDATE();
PRINT 'Completed ' + @CurrentFile + ' in ' + CAST(DATEDIFF(second, @FileStartTime, @FileEndTime) AS VARCHAR(10)) + ' seconds';
PRINT '';");
        }

        var executionBlock = string.Join("\n", executionCommands);

        return $@"/*
================================================================================
MASTER SQL EXECUTION FILE - TRANSACTION CONTROLLED
================================================================================
Generated: {timestamp}
Environment: {Environment}
LoadID: {LoadId}
SessionID: {SessionId}
EntityID: {EntityId}
Total Files: {totalFiles}

TRANSACTION MODE: Single transaction for all files
ERROR HANDLING: First error causes complete rollback

USAGE:
  sqlcmd -S server -d database -E -i ""MASTER_EXECUTE_ALL.sql""

EXECUTION ORDER:
{fileList}
================================================================================
*/

-- SQLCMD Setup
SET NOCOUNT ON;
SET ANSI_WARNINGS OFF;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;  -- Automatically rollback on error

-- Master execution variables
DECLARE @StartTime DATETIME = GETDATE();
DECLARE @CurrentFile VARCHAR(200);
DECLARE @FileStartTime DATETIME;
DECLARE @FileEndTime DATETIME;
DECLARE @TotalFiles INT = {totalFiles};
DECLARE @CurrentFileNum INT = 0;

-- Begin single transaction for all files
BEGIN TRANSACTION;

-- Header
PRINT '';
PRINT '********************************************************************************';
PRINT 'MASTER SQL EXECUTION STARTING - TRANSACTION CONTROLLED';
PRINT '********************************************************************************';
PRINT 'Environment: {Environment}';
PRINT 'LoadID: {LoadId}';
PRINT 'SessionID: {SessionId}';
PRINT 'EntityID: {EntityId}';
PRINT 'Total files: {totalFiles}';
PRINT 'Start time: ' + CONVERT(VARCHAR, GETDATE(), 120);
PRINT '';

-- Execute all files within single transaction
{executionBlock}

-- If we reach here, all files executed successfully
COMMIT TRANSACTION;

-- Final summary
DECLARE @EndTime DATETIME = GETDATE();
DECLARE @TotalSeconds INT = DATEDIFF(second, @StartTime, @EndTime);

PRINT '';
PRINT '********************************************************************************';
PRINT 'MASTER EXECUTION COMPLETED SUCCESSFULLY';
PRINT '********************************************************************************';
PRINT 'Total execution time: ' + CAST(@TotalSeconds AS VARCHAR(10)) + ' seconds';
PRINT 'Files processed: ' + CAST(@TotalFiles AS VARCHAR(10));
PRINT 'Transaction: COMMITTED';
PRINT '';

SELECT
    'MASTER_EXECUTION_COMPLETE' as ExecutionStatus,
    @TotalFiles as FilesProcessed,
    @TotalSeconds as ExecutionTimeSeconds,
    'COMMITTED' as TransactionStatus,
    GETDATE() as CompletionTime;

PRINT 'All files executed successfully within single transaction.';";
    }

    /// <summary>Create the MASTER_EXECUTE_ALL.sql file using :r commands with absolute paths. Exported as an artifact for manual/fallback use; not executed by the automated pipeline (see class-level scope note).</summary>
    private string? CreateMasterExecutionFile(string exportFolder, List<string> exportedFiles)
    {
        try
        {
            var masterFilePath = Path.Combine(exportFolder, "MASTER_EXECUTE_ALL.sql");
            var fileInfoList = new List<(int seq, string filePath, string filename)>();
            var pathValidationErrors = new List<string>();

            foreach (var filePathStr in exportedFiles)
            {
                var fileName = Path.GetFileName(filePathStr);
                if (!File.Exists(filePathStr))
                {
                    pathValidationErrors.Add($"File not found: {filePathStr}");
                    continue;
                }
                try
                {
                    var sequenceNum = int.Parse(fileName.Split('.')[0]);
                    fileInfoList.Add((sequenceNum, Path.GetFullPath(filePathStr), fileName));
                }
                catch
                {
                    _logger.LogWarning("Could not extract sequence from {File}", fileName);
                    fileInfoList.Add((999, Path.GetFullPath(filePathStr), fileName));
                }
            }

            if (pathValidationErrors.Count > 0)
            {
                _logger.LogWarning("Path validation errors: {Errors}", string.Join(", ", pathValidationErrors));
            }
            if (fileInfoList.Count == 0)
            {
                _logger.LogError("No valid files found for master execution file");
                return null;
            }

            fileInfoList = fileInfoList.OrderBy(f => f.seq).ToList();
            var masterContent = BuildMasterFileContent(fileInfoList);
            // sqlcmd expects CRLF line endings (Python opened the file with newline='\r\n').
            var withCrlf = masterContent.Replace("\r\n", "\n").Replace("\n", "\r\n");
            File.WriteAllText(masterFilePath, withCrlf, new UTF8Encoding(false));

            if (File.Exists(masterFilePath)) return masterFilePath;
            _logger.LogError("Master file was not created successfully");
            return null;
        }
        catch (Exception e)
        {
            _logger.LogError("Error creating master execution file: {Error}", e.Message);
            return null;
        }
    }

    /// <summary>Scan exported *_READY.sql files from a single folder and organize by sequence number.</summary>
    public OrderedDictionary<string, SqlFileInfo> ScanExportedSqlFiles(string exportPath, (int start, int end)? sequenceRange = null)
    {
        var sqlFiles = new OrderedDictionary<string, SqlFileInfo>();
        var readyFiles = Directory.GetFiles(exportPath, "*_READY.sql").ToList();
        _logger.LogInformation("Found {Count} ready files in {Path}", readyFiles.Count, exportPath);

        var fileInfoList = new List<(int sequence, string tableName, string filename, string filePath, string originalFilename)>();
        var parsingErrors = new List<string>();

        foreach (var filePath in readyFiles)
        {
            try
            {
                var filename = Path.GetFileNameWithoutExtension(filePath).Replace("_READY", "");
                var sequenceInfo = ParseFilename(filename);
                if (sequenceInfo is null)
                {
                    parsingErrors.Add(Path.GetFileName(filePath));
                    _logger.LogWarning("Could not parse sequence from filename: {File}", Path.GetFileName(filePath));
                    continue;
                }

                var (sequenceNum, tableName) = sequenceInfo.Value;
                if (sequenceRange.HasValue && (sequenceNum < sequenceRange.Value.start || sequenceNum > sequenceRange.Value.end))
                {
                    continue;
                }
                fileInfoList.Add((sequenceNum, tableName, filename, filePath, Path.GetFileName(filePath)));
            }
            catch (Exception e)
            {
                parsingErrors.Add($"{Path.GetFileName(filePath)} ({e.Message})");
                _logger.LogError("Error processing exported file {File}: {Error}", filePath, e.Message);
            }
        }

        if (parsingErrors.Count > 0)
        {
            _logger.LogWarning("Failed to parse {Count} files: {Files}", parsingErrors.Count, string.Join(", ", parsingErrors));
        }

        fileInfoList = fileInfoList.OrderBy(f => f.sequence).ThenBy(f => f.filename, StringComparer.Ordinal).ToList();

        var sequences = fileInfoList.Select(f => f.sequence).ToList();
        if (sequences.Count > 0)
        {
            var missing = Enumerable.Range(sequences.Min(), sequences.Max() - sequences.Min() + 1).Except(sequences).ToList();
            if (missing.Count > 0) _logger.LogWarning("Missing sequences detected: {Missing}", string.Join(", ", missing));
            else _logger.LogInformation("No missing sequences detected - perfect continuity");

            var duplicates = fileInfoList.GroupBy(f => f.sequence)
                .Where(g => g.Count() > 1)
                .OrderBy(g => g.Key);
            foreach (var group in duplicates)
            {
                var names = group.Select(f => f.filename).ToList();
                _logger.LogInformation("Sequence {Seq:D3} maps to {Count} files, executed in this order: {Names}", group.Key, names.Count, string.Join(", ", names));
            }
        }

        foreach (var info in fileInfoList)
        {
            try
            {
                var content = File.ReadAllText(info.filePath, Encoding.UTF8);
                var sqlContent = ExtractSqlContentFromExport(content);

                var sequenceKey = $"{info.sequence:D3}.{info.tableName}";
                var originalKey = sequenceKey;
                var counter = 1;
                while (sqlFiles.ContainsKey(sequenceKey))
                {
                    _logger.LogWarning("Duplicate key detected: {Key}, using suffix _{Counter}", originalKey, counter);
                    sequenceKey = $"{originalKey}_{counter}";
                    counter++;
                }

                sqlFiles[sequenceKey] = new SqlFileInfo
                {
                    Sequence = info.sequence,
                    TableName = info.tableName,
                    Subfolder = "ExecutedQueries",
                    Filename = info.filename,
                    OriginalFilename = info.originalFilename,
                    Path = info.filePath,
                    Content = sqlContent,
                    ReadyForExecution = true,
                };
            }
            catch (Exception e)
            {
                _logger.LogError("Error reading file {File}: {Error}", info.filePath, e.Message);
            }
        }

        _logger.LogInformation("Found {Count} ready SQL files in sequential order", sqlFiles.Count);
        return sqlFiles;
    }

    private static string ExtractSqlContentFromExport(string content)
    {
        var lines = content.Split('\n');
        var sqlLines = new List<string>();
        var inSqlContent = false;

        foreach (var line in lines)
        {
            var stripped = line.Trim();
            if (stripped.Length == 0 || stripped.StartsWith("--"))
            {
                if (inSqlContent) sqlLines.Add(line);
                continue;
            }
            inSqlContent = true;
            sqlLines.Add(line);
        }
        return string.Join("\n", sqlLines);
    }

    // ------------------------------------------------------------------
    // Checkpoint / resume for the numbered SQL files
    // ------------------------------------------------------------------

    private (int? loadId, string? customerCode, string? db, string? runId) ProgressIdentity()
    {
        var loadId = LoadId ?? ToNullableInt(Config.GetVariable("LOADID"));
        var customerCode = CustomerCode ?? Config.GetVariable("CUSTOMERCODE") as string;
        var db = DbName ?? Config.GetVariable("DB") as string;
        return (loadId, customerCode, db, RunId);
    }

    private static int? ToNullableInt(object? value)
    {
        if (value is null) return null;
        if (value is int i) return i;
        if (value is long l) return (int)l;
        return int.TryParse(value.ToString(), out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Insert this file's checkpoint row using the caller's transaction, so it commits (or rolls
    /// back) together with the SQL it records. Recording it separately would let a checkpoint
    /// claim work that was rolled back, or miss work that was kept.
    /// </summary>
    private void RecordSqlProgress(SqlTransaction transaction, SqlFileInfo fileInfo, long rowsAffected)
    {
        var identity = ProgressIdentity();
        if (identity.loadId is null)
        {
            if (!_warnedNoLoadId)
            {
                _logger.LogWarning("No LoadID available; SQL progress will not be checkpointed and --resume-load-id will not work for this run");
                _warnedNoLoadId = true;
            }
            return;
        }

        try
        {
            using var cmd = new SqlCommand($@"
                INSERT INTO dbo.[{ProgressTable}]
                    (LoadID, Customer_Code, db, RunID, Sequence, Filename, Table_Name, Rows_Affected)
                VALUES (@LoadID, @CustomerCode, @Db, @RunID, @Sequence, @Filename, @TableName, @RowsAffected)",
                transaction.Connection, transaction);
            cmd.Parameters.AddWithValue("@LoadID", identity.loadId.Value);
            cmd.Parameters.AddWithValue("@CustomerCode", identity.customerCode ?? "");
            cmd.Parameters.AddWithValue("@Db", (object?)identity.db ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@RunID", (object?)identity.runId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Sequence", fileInfo.Sequence);
            cmd.Parameters.AddWithValue("@Filename", fileInfo.Filename);
            cmd.Parameters.AddWithValue("@TableName", (object?)fileInfo.TableName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@RowsAffected", rowsAffected);
            cmd.ExecuteNonQuery();
        }
        catch (Exception e)
        {
            _logger.LogWarning(
                "Could not record SQL progress for {Filename}: {ExceptionType}: {Error}. Apply SQL/Schemas/Migrations/002.DT_Migration_SQLProgress.sql to enable resume.",
                fileInfo.Filename, e.GetType().Name, e.Message);
        }
    }

    private HashSet<string> CompletedSqlFiles(SqlConnection connection)
    {
        if (ResumeLoadId is null) return new HashSet<string>();
        var loadId = ResumeLoadId.Value;

        HashSet<string> completed;
        try
        {
            using var cmd = new SqlCommand($"SELECT Filename FROM dbo.[{ProgressTable}] WHERE LoadID = @LoadID", connection);
            cmd.Parameters.AddWithValue("@LoadID", loadId);
            using var reader = cmd.ExecuteReader();
            completed = new HashSet<string>();
            while (reader.Read()) completed.Add(reader.GetString(0));
        }
        catch (Exception e)
        {
            _logger.LogError("Could not read SQL progress for LoadID {LoadId}: {ExceptionType}: {Error}. Refusing to guess which files ran.", loadId, e.GetType().Name, e.Message);
            throw;
        }

        if (completed.Count > 0) AssertCheckpointMatchesData(connection, loadId, completed);
        return completed;
    }

    /// <summary>Refuse to resume when the load's data was removed behind the checkpoint.</summary>
    private void AssertCheckpointMatchesData(SqlConnection connection, int loadId, HashSet<string> completed)
    {
        // Python: name.split('.',1)[0].lstrip('0') in ('1','01','001'). lstrip('0') on any of
        // those three strings can only ever produce '1' (or '' for an all-zero string), so this
        // reduces to a single equality check.
        var seedsAccounts = completed.Any(name => name.Split('.', 2)[0].TrimStart('0') == "1");
        if (!seedsAccounts) return;

        long accounts;
        try
        {
            using var cmd = new SqlCommand("SELECT COUNT_BIG(*) FROM dbo.tblAccount WHERE LoadID = @LoadID", connection);
            cmd.Parameters.AddWithValue("@LoadID", loadId);
            accounts = Convert.ToInt64(cmd.ExecuteScalar());
        }
        catch (Exception e)
        {
            _logger.LogWarning("Could not confirm LoadID {LoadId} still has data: {Error}", loadId, e.Message);
            return;
        }

        if (accounts == 0)
        {
            throw new InvalidOperationException(
                $"Refusing to resume LoadID {loadId}: the checkpoint records {completed.Count} completed file(s), " +
                "but tblAccount has no rows for this load. Its data was deleted outside this pipeline (for example " +
                "by SQL/Procedures/DT Delete Migrated Data.sql, which does not clear the progress tables). " +
                "Resuming would skip work that no longer exists. Clear the stale checkpoint first:\n" +
                $"    DELETE FROM dbo.{ProgressTable} WHERE LoadID = {loadId};\n" +
                $"    DELETE FROM dbo.DT_Migration_LoopProgress WHERE LoadID = {loadId};\n" +
                "then run without --resume-load-id to migrate the customer afresh.");
        }
    }

    /// <summary>Tell the operator exactly how to continue from the failure.</summary>
    private void LogResumeHint(OrderedDictionary<string, SqlExecutionResult> executionResults)
    {
        var identity = ProgressIdentity();
        var failed = executionResults.Values.Where(r => r.Error != null).ToList();
        var committed = executionResults.Values.Count(r => r.Executed && r.Error is null);

        if (failed.Count > 0)
        {
            var first = failed[0];
            _logger.LogError("Failed on sequence {Sequence} ({TableName}): {Error}", first.Sequence, first.TableName, first.Error);
        }
        _logger.LogError("{Count} file(s) committed and will be skipped on resume.", committed);

        if (identity.loadId.HasValue)
        {
            _logger.LogError("To continue after fixing the cause: rerun with --resume-load-id {LoadId}", identity.loadId);
        }
    }

    /// <summary>Report where the SQL phase spent its time.</summary>
    private void LogTimingSummary(OrderedDictionary<string, SqlExecutionResult> executionResults, int topN = 10)
    {
        var ran = executionResults.Values.Where(r => r.Executed && r.Error is null).ToList();
        if (ran.Count == 0) return;

        var total = ran.Sum(r => r.ExecutionTimeSeconds);
        var slowest = ran.OrderByDescending(r => r.ExecutionTimeSeconds).Take(topN);

        _logger.LogInformation("SQL phase timing: {Count} file(s), {Total:F2}s total", ran.Count, total);
        foreach (var r in slowest)
        {
            var share = total > 0 ? r.ExecutionTimeSeconds / total * 100 : 0;
            _logger.LogInformation("    seq {Sequence:D2} {TableName}: {Seconds:F2}s ({Share:F0}%), {Rows:N0} rows",
                r.Sequence, r.TableName, r.ExecutionTimeSeconds, share, r.RowsAffected);
        }

        var empty = ran.Where(r => r.RowsAffected == 0).ToList();
        if (empty.Count > 0)
        {
            var names = string.Join(", ", empty.Select(r => $"{r.Sequence:D2} {r.TableName}"));
            _logger.LogInformation("{Count} file(s) affected 0 rows: {Names}", empty.Count, names);
        }
    }

    // ------------------------------------------------------------------
    // Execution engines
    // ------------------------------------------------------------------

    /// <summary>
    /// Execute SQL files with Microsoft.Data.SqlClient, one transaction per file (commit after
    /// each success, roll back only the failing file). Merged port of Python's
    /// _execute_with_pyodbc, which is the execution path actually used in production
    /// (see class-level scope note); _execute_with_sqlalchemy's separate all-or-nothing,
    /// non-checkpointed transaction model was not ported since it is unreachable dead code.
    /// </summary>
    public OrderedDictionary<string, SqlExecutionResult> ExecuteWithSqlClient(
        OrderedDictionary<string, SqlFileInfo> sqlFiles, bool dryRun = true, bool continueOnError = false)
    {
        _logger.LogInformation("Executing {Count} SQL files with per-file transactions (dry_run={DryRun})", sqlFiles.Count, dryRun);

        var executionResults = new OrderedDictionary<string, SqlExecutionResult>();

        if (dryRun)
        {
            var i = 0;
            foreach (var (key, fileInfo) in sqlFiles)
            {
                i++;
                if (fileInfo.Filename.Contains("MASTER_EXECUTE_ALL")) continue;

                executionResults[key] = new SqlExecutionResult
                {
                    ExecutionOrder = i,
                    Sequence = fileInfo.Sequence,
                    TableName = fileInfo.TableName,
                    Subfolder = fileInfo.Subfolder,
                    FilePath = fileInfo.Path,
                    Method = "sqlclient_per_file_transaction",
                    Executed = false,
                    DryRun = true,
                    SqlPreview = Truncate(fileInfo.Content, 200) + "...",
                };
            }
            return executionResults;
        }

        if (Config.DbHelper is null) throw new InvalidOperationException("Database helper not available");

        var totalStartTime = DateTime.UtcNow;
        var successfulExecutions = 0;

        try
        {
            var connection = Config.DbHelper.GetConnection();

            var alreadyDone = CompletedSqlFiles(connection);
            if (alreadyDone.Count > 0)
            {
                _logger.LogInformation("Resuming LoadID {LoadId}: {Count} file(s) already completed and will be skipped", ResumeLoadId, alreadyDone.Count);
            }

            try
            {
                var i = 0;
                foreach (var (key, fileInfo) in sqlFiles)
                {
                    i++;
                    if (fileInfo.Filename.Contains("MASTER_EXECUTE_ALL"))
                    {
                        _logger.LogInformation("Skipping master file in individual execution mode");
                        continue;
                    }

                    var filename = fileInfo.Filename;
                    if (alreadyDone.Contains(filename))
                    {
                        _logger.LogInformation("[{I}/{Count}] skipping {File} (already completed)", i, sqlFiles.Count, filename);
                        executionResults[key] = new SqlExecutionResult
                        {
                            ExecutionOrder = i,
                            Sequence = fileInfo.Sequence,
                            TableName = fileInfo.TableName,
                            Subfolder = fileInfo.Subfolder,
                            FilePath = fileInfo.Path,
                            Method = "sqlclient_per_file_transaction",
                            Executed = false,
                            Skipped = true,
                            Resumed = true,
                            TransactionMode = "per_file",
                            TransactionCommitted = true,
                        };
                        continue;
                    }

                    var fileStartTime = DateTime.UtcNow;
                    _logger.LogInformation("[{I}/{Count}] seq {Sequence:D2} {File} - running", i, sqlFiles.Count, fileInfo.Sequence, filename);

                    using var transaction = connection.BeginTransaction();
                    try
                    {
                        var sqlContent = fileInfo.Content;
                        if (string.IsNullOrEmpty(sqlContent)) throw new InvalidOperationException("SQL content is empty");

                        using var cmd = new SqlCommand(sqlContent, connection, transaction) { CommandTimeout = 0 };
                        var rowsAffectedRaw = cmd.ExecuteNonQuery();
                        var rowsAffected = rowsAffectedRaw < 0 ? 0 : rowsAffectedRaw; // -1 for statements with no row count

                        var executionTime = (DateTime.UtcNow - fileStartTime).TotalSeconds;
                        var rowsPerSecond = executionTime > 0 ? Math.Round(rowsAffected / executionTime, 2) : 0;

                        RecordSqlProgress(transaction, fileInfo, rowsAffected);
                        transaction.Commit();

                        executionResults[key] = new SqlExecutionResult
                        {
                            ExecutionOrder = i,
                            Sequence = fileInfo.Sequence,
                            TableName = fileInfo.TableName,
                            Subfolder = fileInfo.Subfolder,
                            FilePath = fileInfo.Path,
                            Method = "sqlclient_per_file_transaction",
                            Executed = true,
                            RowsAffected = rowsAffected,
                            ExecutionTimeSeconds = Math.Round(executionTime, 2),
                            StartTime = fileStartTime,
                            EndTime = DateTime.UtcNow,
                            RowsPerSecond = rowsPerSecond,
                            TransactionMode = "per_file",
                            TransactionCommitted = true,
                        };

                        successfulExecutions++;
                        _logger.LogInformation("[{I}/{Count}] seq {Sequence:D2} {File} - OK, {Rows:N0} rows in {Time:F2}s ({Rate:N0} rows/sec)",
                            i, sqlFiles.Count, fileInfo.Sequence, filename, rowsAffected, executionTime, rowsPerSecond);
                    }
                    catch (Exception fileError)
                    {
                        var executionTime = (DateTime.UtcNow - fileStartTime).TotalSeconds;
                        try
                        {
                            transaction.Rollback();
                            _logger.LogInformation("Rolled back {File}; {Count} earlier file(s) remain committed", filename, successfulExecutions);
                        }
                        catch (Exception rollbackError)
                        {
                            _logger.LogError("Failed to roll back {File}: {Error}", filename, rollbackError.Message);
                        }

                        executionResults[key] = new SqlExecutionResult
                        {
                            ExecutionOrder = i,
                            Sequence = fileInfo.Sequence,
                            TableName = fileInfo.TableName,
                            Subfolder = fileInfo.Subfolder,
                            FilePath = fileInfo.Path,
                            Method = "sqlclient_per_file_transaction",
                            Executed = false,
                            ExecutionTimeSeconds = Math.Round(executionTime, 2),
                            Error = fileError.Message,
                            TransactionMode = "per_file",
                            TransactionCommitted = false,
                        };

                        _logger.LogError("[{I}/{Count}] {Sequence:D2} - {TableName} FAILED: {Error}", i, sqlFiles.Count, fileInfo.Sequence, fileInfo.TableName, fileError.Message);

                        if (!continueOnError) throw;
                    }
                }

                _logger.LogInformation("Committed {Count} file(s) individually in {Time:F2}s", successfulExecutions, (DateTime.UtcNow - totalStartTime).TotalSeconds);
                LogTimingSummary(executionResults);
            }
            catch (Exception)
            {
                _logger.LogError("SQL execution stopped after {Time:F2}s", (DateTime.UtcNow - totalStartTime).TotalSeconds);
                LogTimingSummary(executionResults);
                LogResumeHint(executionResults);
            }
        }
        catch (Exception connError)
        {
            _logger.LogError("Connection error during SqlClient execution: {Error}", connError.Message);
            foreach (var (key, fileInfo) in sqlFiles)
            {
                executionResults[key] = new SqlExecutionResult
                {
                    Sequence = fileInfo.Sequence,
                    TableName = fileInfo.TableName,
                    Subfolder = fileInfo.Subfolder,
                    FilePath = fileInfo.Path,
                    Method = "sqlclient_per_file_transaction",
                    Executed = false,
                    Error = $"Connection error: {connError.Message}",
                    TransactionMode = "per_file",
                };
            }
            successfulExecutions = 0;
        }

        var failedExecutions = sqlFiles.Count - successfulExecutions;
        _logger.LogInformation("SqlClient per-file execution completed: {Success} committed, {Failed} failed/rolled back", successfulExecutions, failedExecutions);
        return executionResults;
    }

    /// <summary>
    /// Execute SQL files with sqlcmd.exe, one process per file, stopping on first error.
    /// useMasterFile is accepted for signature parity but the master-file-transaction path was
    /// not ported (see class-level scope note) — the only real caller always passes false.
    /// </summary>
    public OrderedDictionary<string, SqlExecutionResult> ExecuteWithSqlcmd(
        OrderedDictionary<string, SqlFileInfo> sqlFiles, bool dryRun = true, bool continueOnError = false, bool useMasterFile = false)
    {
        if (!continueOnError)
        {
            _logger.LogInformation("Transaction mode: Single failure will stop entire process");
        }
        if (useMasterFile)
        {
            _logger.LogWarning("useMasterFile=true is not supported in this port (unreachable in the original production path); executing files individually instead");
        }
        return ExecuteIndividualFilesWithSqlcmdStrict(sqlFiles, dryRun);
    }

    private OrderedDictionary<string, SqlExecutionResult> ExecuteIndividualFilesWithSqlcmdStrict(
        OrderedDictionary<string, SqlFileInfo> sqlFiles, bool dryRun = true)
    {
        _logger.LogInformation("Executing {Count} SQL files individually with strict error handling (dry_run={DryRun})", sqlFiles.Count, dryRun);

        var executionResults = new OrderedDictionary<string, SqlExecutionResult>();
        var successfulExecutions = 0;
        var i = 0;
        var filesList = sqlFiles.ToList();

        foreach (var (key, fileInfo) in filesList)
        {
            i++;
            var result = new SqlExecutionResult
            {
                ExecutionOrder = i,
                Sequence = fileInfo.Sequence,
                TableName = fileInfo.TableName,
                Subfolder = fileInfo.Subfolder,
                FilePath = fileInfo.Path,
                Method = "sqlcmd_individual_strict",
                TransactionMode = "individual",
            };

            _logger.LogInformation("[{I}/{Count}] Processing sequence {Sequence:D2}: {TableName}", i, sqlFiles.Count, fileInfo.Sequence, fileInfo.TableName);

            if (dryRun)
            {
                result.DryRun = true;
                result.SqlPreview = Truncate(fileInfo.Content, 200) + "...";
                executionResults[key] = result;
                continue;
            }

            try
            {
                var startTime = DateTime.UtcNow;
                var (success, output) = Config.DbHelper!.ExecuteSqlcmd(fileInfo.Path, additionalArgs: new[] { "-b", "-V", "1" });
                var endTime = DateTime.UtcNow;

                if (success)
                {
                    result.Executed = true;
                    result.RowsAffected = ExtractRowsFromSqlcmdOutput(output);
                    result.ExecutionTimeSeconds = (endTime - startTime).TotalSeconds;
                    result.TransactionCommitted = true;
                    executionResults[key] = result;

                    successfulExecutions++;
                    _logger.LogInformation("[{I}/{Count}] {Sequence:D2} - {TableName}: {Rows:N0} rows affected in {Time:F2}s",
                        i, sqlFiles.Count, fileInfo.Sequence, fileInfo.TableName, result.RowsAffected, result.ExecutionTimeSeconds);
                }
                else
                {
                    result.Error = output;
                    executionResults[key] = result;
                    _logger.LogError("[{I}/{Count}] {Sequence:D2} - {TableName} FAILED: {Output}", i, sqlFiles.Count, fileInfo.Sequence, fileInfo.TableName, output);
                    _logger.LogError("STOPPING execution due to error (strict mode)");

                    foreach (var (remainingKey, remainingInfo) in filesList.Skip(i))
                    {
                        executionResults[remainingKey] = new SqlExecutionResult
                        {
                            Sequence = remainingInfo.Sequence,
                            TableName = remainingInfo.TableName,
                            Subfolder = remainingInfo.Subfolder,
                            FilePath = remainingInfo.Path,
                            Method = "sqlcmd_individual_strict",
                            Executed = false,
                            Error = $"Skipped due to error in {fileInfo.TableName}",
                            Skipped = true,
                            TransactionMode = "individual",
                        };
                    }
                    break;
                }
            }
            catch (Exception e)
            {
                result.Error = e.Message;
                executionResults[key] = result;
                _logger.LogError("[{I}/{Count}] {Sequence:D2} - {TableName} FAILED: {Error}", i, sqlFiles.Count, fileInfo.Sequence, fileInfo.TableName, e.Message);
                _logger.LogError("STOPPING execution due to exception (strict mode)");
                break;
            }
        }

        var failedExecutions = sqlFiles.Count - successfulExecutions;
        _logger.LogInformation("Individual strict execution completed: {Success} successful, {Failed} failed/skipped", successfulExecutions, failedExecutions);
        return executionResults;
    }

    private static long ExtractRowsFromSqlcmdOutput(string output)
    {
        string[] patterns =
        {
            @"\((\d+) rows? affected\)",
            @"(\d+) rows? affected",
            @"(\d+) row\(s\) affected",
        };
        foreach (var pattern in patterns)
        {
            var matches = Regex.Matches(output, pattern, RegexOptions.IgnoreCase);
            if (matches.Count > 0) return matches.Sum(m => long.Parse(m.Groups[1].Value));
        }
        return 0;
    }

    private static string Truncate(string s, int maxLen) => s.Length <= maxLen ? s : s[..maxLen];

    // ------------------------------------------------------------------
    // Post-migration metrics
    // ------------------------------------------------------------------

    public Dictionary<string, ExpandedMetricConfig> ExpandMetricsConfiguration(JsonObject compactConfig)
    {
        var expanded = new Dictionary<string, ExpandedMetricConfig>();

        foreach (var (tableKey, tableConfigNode) in compactConfig)
        {
            var tableConfig = tableConfigNode?.AsObject();
            var baseConfig = tableConfig?["base_config"]?.AsObject();
            var metrics = tableConfig?["metrics"]?.AsArray();

            if (metrics is null || metrics.Count == 0)
            {
                _logger.LogDebug("No metrics defined for table {Table}, skipping", tableKey);
                continue;
            }

            var table = (string?)baseConfig?["table"] ?? tableKey;
            var filterBy = ((string?)baseConfig?["filter_by"] ?? "loadid").ToLowerInvariant();
            var fromTable = (string?)baseConfig?["from_table"];

            for (int i = 0; i < metrics.Count; i++)
            {
                var metric = metrics[i]?.AsObject();
                if (metric is null) continue;

                var metricKey = $"{tableKey}_{(string?)metric["type"]}_{i}";
                expanded[metricKey] = new ExpandedMetricConfig
                {
                    Table = table,
                    FilterBy = filterBy,
                    FromTable = fromTable,
                    Function = (string?)metric["type"] ?? "sum",
                    Column = (string?)metric["column"] ?? "",
                    Description = (string?)metric["description"],
                    ResultColumn = (string?)metric["result_column"] ?? "",
                };
            }
        }
        return expanded;
    }

    public string GenerateMetricsQuery(string metricKey, ExpandedMetricConfig config, int? loadId, int? sessionId)
    {
        try
        {
            var function = config.Function.ToUpperInvariant();
            var query = function switch
            {
                "COUNT" => $"SELECT COUNT({config.Column}) FROM {config.Table}",
                "SUM" => $"SELECT SUM({config.Column}) FROM {config.Table}",
                "AVG" => $"SELECT AVG({config.Column}) FROM {config.Table}",
                "MAX" => $"SELECT MAX({config.Column}) FROM {config.Table}",
                "MIN" => $"SELECT MIN({config.Column}) FROM {config.Table}",
                _ => throw new ArgumentException($"Unsupported function: {function}"),
            };

            switch (config.FilterBy.ToLowerInvariant())
            {
                case "loadid":
                    query += $" WHERE LoadID = {loadId}";
                    break;
                case "createsessionid":
                    query += $" WHERE CreateSessionID = {sessionId}";
                    break;
                case "sessionid":
                    query += $" WHERE SessionID = {sessionId}";
                    break;
                default:
                    _logger.LogWarning("Unknown filter_by '{FilterBy}' for {MetricKey}, using LoadID", config.FilterBy, metricKey);
                    query += $" WHERE LoadID = {loadId}";
                    break;
            }

            return query;
        }
        catch (Exception e)
        {
            _logger.LogError("Error generating query for {MetricKey}: {Error}", metricKey, e.Message);
            throw;
        }
    }

    /// <summary>Collect post-migration metrics using the expanded metrics configuration (processing_stats_metrics.json).</summary>
    public MigrationMetricsResult CollectMigrationMetrics(int? loadId, int? sessionId, ILogger customerLogger)
    {
        try
        {
            var compactConfig = Config.ProcessingStats;
            if (compactConfig.Count == 0)
            {
                customerLogger.LogWarning("No processing_stats configuration found in config_parser");
                return new MigrationMetricsResult();
            }

            var metricsConfig = ExpandMetricsConfiguration(compactConfig);
            if (metricsConfig.Count == 0)
            {
                customerLogger.LogWarning("No expanded metrics configuration available");
                return new MigrationMetricsResult();
            }

            customerLogger.LogInformation("Collecting migration metrics for LoadID: {LoadId}, SessionID: {SessionId}", loadId, sessionId);

            if (Config.DbHelper is null)
            {
                customerLogger.LogError("Database connection not available for metrics collection");
                return new MigrationMetricsResult();
            }

            var tableMetrics = new Dictionary<string, TableMigrationMetrics>();
            var successfulQueries = 0;
            var failedQueries = 0;

            foreach (var (metricKey, config) in metricsConfig)
            {
                try
                {
                    var query = GenerateMetricsQuery(metricKey, config, loadId, sessionId);
                    var resultTable = Config.DbHelper.ExecuteQuery(query);

                    if (!tableMetrics.TryGetValue(config.Table, out var metrics))
                    {
                        metrics = new TableMigrationMetrics
                        {
                            TableName = config.Table,
                            FromTable = config.FromTable,
                            StartTime = DateTime.Now,
                            EndTime = DateTime.Now,
                        };
                        tableMetrics[config.Table] = metrics;
                    }

                    var raw = resultTable.Rows.Count > 0 ? resultTable.Rows[0][0] : null;
                    if (raw != null && raw != DBNull.Value)
                    {
                        try
                        {
                            metrics.SetResultColumn(config.ResultColumn, Convert.ToDouble(raw, CultureInfo.InvariantCulture));
                        }
                        catch (Exception conversionError)
                        {
                            customerLogger.LogWarning("Could not convert {Value} (type: {Type}) to number: {Error}", raw, raw.GetType().Name, conversionError.Message);
                            metrics.SetResultColumn(config.ResultColumn, 0);
                        }
                    }
                    else
                    {
                        metrics.SetResultColumn(config.ResultColumn, 0);
                    }
                    successfulQueries++;
                }
                catch (Exception e)
                {
                    failedQueries++;
                    customerLogger.LogError("Failed to collect metric {MetricKey}: {Error}", metricKey, e.Message);

                    if (!tableMetrics.TryGetValue(config.Table, out var metrics))
                    {
                        tableMetrics[config.Table] = new TableMigrationMetrics
                        {
                            TableName = config.Table,
                            FromTable = config.FromTable,
                            StartTime = DateTime.Now,
                            EndTime = DateTime.Now,
                            QuerySuccessful = false,
                            Success = false,
                            ErrorMessage = e.Message,
                        };
                    }
                    else
                    {
                        metrics.QuerySuccessful = false;
                        metrics.Success = false;
                        metrics.ErrorMessage = e.Message;
                    }
                }
            }

            var totalRecordsMigrated = tableMetrics.Values.Sum(m => m.RowsInserted);
            customerLogger.LogInformation("Migration metrics summary:");
            customerLogger.LogInformation("  Total records migrated: {Count:N0}", totalRecordsMigrated);

            return new MigrationMetricsResult
            {
                Tables = tableMetrics,
                Summary = new MigrationMetricsSummary
                {
                    TotalRecordsMigrated = totalRecordsMigrated,
                    SuccessfulQueries = successfulQueries,
                    FailedQueries = failedQueries,
                    TablesProcessed = tableMetrics.Count,
                },
            };
        }
        catch (Exception e)
        {
            customerLogger.LogError("Critical error in collect_migration_metrics: {Error}", e.Message);
            return new MigrationMetricsResult();
        }
    }

    public CustomerProcessingErrorResult CreateErrorResult(string customerCode, string errorMessage)
        => new()
        {
            CustomerCode = customerCode,
            EntityId = EntityId,
            ValidationFailed = false,
            ProcessingSuccess = false,
            SqlMigrationCompleted = false,
            Error = errorMessage,
        };

    /// <summary>Clean up resources - only close connections if this instance owns them.</summary>
    public void Cleanup()
    {
        if (_ownsConfig)
        {
            Config.Cleanup();
            _logger.LogInformation("SQLMigrationManager closed own config connection");
        }
        else
        {
            _logger.LogDebug("SQLMigrationManager using shared config - not closing");
        }
    }

    public void Dispose() => Cleanup();
}
