using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Extensions.Logging;
using RcsDtMigration.Configuration;
using RcsDtMigration.Data;

namespace RcsDtMigration.Staging;

/// <summary>Process staging CSV files using database and configuration management. Ported from process_staging.py.</summary>
public class StagingProcessor
{
    // Bytes read from the head of a file for encoding detection. Enough to cover a
    // BOM and a representative sample, without loading a multi-GB extract into RAM.
    private const int EncodingSampleBytes = 256 * 1024;

    // Default sink for LoadStagingFileGroup.
    //
    // Still unexercised against Azure SQL with Entra authentication (bcp -G). If that
    // path fails, set this back to false; LoadStagingFileGroup also falls back to the
    // SqlBulkCopy sink automatically when the bcp utility is not present at all.
    public bool PreferBcp { get; set; } = true;

    private readonly string _environment;
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;

    public DatabaseHelper? DbHelper { get; private set; }
    public ConfigParser? Config { get; private set; }
    private bool _ownsDbConnection;
    private bool _ownsConfig;

    public Dictionary<string, string> FilePaths { get; } = new();
    private readonly Dictionary<(string schema, string table), Dictionary<string, ColumnInfo>> _tableColumnsCache = new();

    private static readonly Regex SeqRe = new(@"_(\d{4})\.csv$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public StagingProcessor(string environment, ILoggerFactory loggerFactory, DatabaseHelper? sharedDbHelper = null, ConfigParser? sharedConfigParser = null)
    {
        _environment = environment;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<StagingProcessor>();

        DbHelper = sharedDbHelper;
        Config = sharedConfigParser;
        _ownsDbConnection = sharedDbHelper is null;
        _ownsConfig = sharedConfigParser is null;
    }

    public bool Initialize()
    {
        try
        {
            if (Config is null)
            {
                Config = new ConfigParser(_environment, _loggerFactory);
                Config.LoadConfigs();
                _ownsConfig = true;
            }

            if (DbHelper is null)
            {
                if (Config.InitDatabase())
                {
                    Config.ResolveDatabaseVars();
                    DbHelper = Config.DbHelper;
                    _ownsDbConnection = true;
                }
                else
                {
                    _logger.LogError("Failed to initialize database connection");
                    return false;
                }
            }
            else
            {
                _logger.LogInformation("Using shared database connection for staging processor");
            }

            LoadFilePaths();
            _logger.LogInformation("Staging processor initialized for {Environment}", _environment);
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError("Failed to initialize staging processor: {Error}", e.Message);
            return false;
        }
    }

    private void LoadFilePaths()
    {
        try
        {
            var pathVars = Config!.GetCategoryVariables("path");

            string? networkServer = null, networkShare = null;
            if (DbHelper != null)
            {
                networkServer = DbHelper.Config.GetValueOrDefault("NETWORK_SERVER");
                networkShare = DbHelper.Config.GetValueOrDefault("NETWORK_SHARE");
            }

            var csvTemplate = (string?)pathVars.GetValueOrDefault("CSV_PATH_TEMPLATE") ?? "//{server}/{share}/Debtrak/";
            var outputTemplate = (string?)pathVars.GetValueOrDefault("OUTPUT_PATH_TEMPLATE") ?? "//{server}/{share}/Debtrak/Migration/";
            var sqlPath = (string?)pathVars.GetValueOrDefault("SQL_FILE_PATH") ?? "SQL/migration queries/*.sql";

            FilePaths["csv"] = csvTemplate.Replace("{server}", networkServer).Replace("{share}", networkShare);
            FilePaths["output"] = outputTemplate.Replace("{server}", networkServer).Replace("{share}", networkShare);
            FilePaths["sql"] = sqlPath;
        }
        catch (Exception e)
        {
            _logger.LogError("Error loading file paths: {Error}", e.Message);
        }
    }

    /// <summary>Extract the 4-digit sequence number from the file name, or 0 if absent.</summary>
    public int GetSequenceNumber(string path)
    {
        var match = SeqRe.Match(Path.GetFileName(path));
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    /// <summary>
    /// Detect a file's text encoding from its byte content. Simplified from the Python original
    /// (which used charset_normalizer's statistical detector): checks for a BOM, then tries a
    /// strict UTF-8 decode of the sample, and falls back to Windows-1252 — the common legacy
    /// encoding for these exports — rather than full statistical language/charset inference.
    /// </summary>
    public Encoding DetectEncoding(string filePath, int sampleBytes = EncodingSampleBytes)
    {
        try
        {
            byte[] sample;
            using (var fs = File.OpenRead(filePath))
            {
                var toRead = (int)Math.Min(sampleBytes, fs.Length);
                sample = new byte[toRead];
                var read = 0;
                while (read < toRead)
                {
                    var n = fs.Read(sample, read, toRead - read);
                    if (n == 0) break;
                    read += n;
                }
            }
            if (sample.Length == 0) return new UTF8Encoding(false);

            if (sample.Length >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF) return new UTF8Encoding(false);
            if (sample.Length >= 2 && sample[0] == 0xFF && sample[1] == 0xFE) return Encoding.Unicode;
            if (sample.Length >= 2 && sample[0] == 0xFE && sample[1] == 0xFF) return Encoding.BigEndianUnicode;

            try
            {
                new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(sample);
                return new UTF8Encoding(false);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(1252);
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning("Encoding detection failed for {File}: {Error}", filePath, e.Message);
            return new UTF8Encoding(false);
        }
    }

    /// <summary>Get a table's columns from the database, keyed by lowercase column name. Cached per (schema, table).</summary>
    public Dictionary<string, ColumnInfo> GetTableColumns(string tableName, string schema = "dbo")
    {
        if (DbHelper is null)
        {
            _logger.LogError("Database connection not available");
            return new Dictionary<string, ColumnInfo>();
        }

        var cacheKey = (schema.ToLowerInvariant(), tableName.ToLowerInvariant());
        if (_tableColumnsCache.TryGetValue(cacheKey, out var cached)) return cached;

        var result = new Dictionary<string, ColumnInfo>();
        try
        {
            var table = DbHelper.ExecuteQuery(
                "SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, IS_NULLABLE " +
                "FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table " +
                "ORDER BY ORDINAL_POSITION",
                new Dictionary<string, object?> { ["schema"] = schema, ["table"] = tableName });

            foreach (DataRow row in table.Rows)
            {
                var name = (string)row["COLUMN_NAME"];
                result[name.ToLowerInvariant()] = new ColumnInfo
                {
                    Name = name,
                    DataType = (string)row["DATA_TYPE"],
                    MaxLength = row["CHARACTER_MAXIMUM_LENGTH"] == DBNull.Value ? null : Convert.ToInt32(row["CHARACTER_MAXIMUM_LENGTH"]),
                    Nullable = (string)row["IS_NULLABLE"] == "YES",
                };
            }
            _tableColumnsCache[cacheKey] = result;
        }
        catch (Exception e)
        {
            _logger.LogWarning("Failed to get columns for {Table}: {Error}", tableName, e.Message);
        }
        return result;
    }

    /// <summary>Get staging CSV files from the input directory (matches *RC_*.csv).</summary>
    public List<string> GetStagingFiles()
    {
        try
        {
            var csvPath = FilePaths.GetValueOrDefault("csv", "");
            if (!Directory.Exists(csvPath))
            {
                _logger.LogError("Error accessing staging files: directory not found: {Path}", csvPath);
                return new List<string>();
            }
            var files = Directory.GetFiles(csvPath, "*RC_*.csv").ToList();
            _logger.LogInformation("Found {Count} staging CSV files matching *RC_*.csv", files.Count);
            return files;
        }
        catch (Exception e)
        {
            _logger.LogError("Error accessing staging files: {Error}", e.Message);
            return new List<string>();
        }
    }

    /// <summary>
    /// Match a filename to a target table name based on the parts after 'RC_' in the filename.
    /// SMAUS_SM9596_RC_NOTES_EXTRACT_0001.csv -> NOTES_EXTRACT -> mapped table.
    /// </summary>
    public (string? keyword, string? tableName, string? customerCode) MatchFile(string filename)
    {
        var parts = Path.GetFileNameWithoutExtension(filename).Split('_');
        string customerCode;
        int rcIndex;
        try
        {
            customerCode = parts[1];
            rcIndex = Array.IndexOf(parts, "RC");
            if (rcIndex < 0) throw new InvalidOperationException("'RC' not found in filename parts");
        }
        catch (Exception e)
        {
            _logger.LogError("Failed to parse {Filename}: {Error}", filename, e.Message);
            return (null, null, null);
        }

        var keywordParts = new List<string>();
        for (int i = rcIndex + 1; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p.Length == 4 && p.All(char.IsDigit)) break; // stop at 4-digit sequence number
            keywordParts.Add(p);
        }

        var keyword = string.Join("_", keywordParts).ToUpperInvariant();
        var tableKeyword = Config?.GetTableName(keyword);
        return (keyword, tableKeyword, customerCode);
    }

    // ------------------------------------------------------------------
    // CSV reading
    // ------------------------------------------------------------------
    //
    // CsvHelper's raw parser (rather than its typed/by-name reader) is used deliberately:
    // it never throws on ragged rows or duplicate/blank headers, which is what the Python
    // original needed three escalating pandas parser tiers (warn -> python engine -> skip)
    // to achieve. Short rows are padded with null, long rows are truncated to the header
    // width, and bad data is logged rather than aborting the read.

    private static CsvConfiguration PermissiveCsvConfig() => new(CultureInfo.InvariantCulture)
    {
        Delimiter = ",",
        Mode = CsvMode.RFC4180,
        BadDataFound = null,
        MissingFieldFound = null,
    };

    /// <summary>Stream one CSV file as fixed-size DataTable chunks. Always yields at least one (possibly empty) table.</summary>
    public IEnumerable<DataTable> ReadCsvChunks(string path, int chunkRows)
    {
        var encoding = DetectEncoding(path);
        using var textReader = new StreamReader(path, encoding);
        using var parser = new CsvParser(textReader, PermissiveCsvConfig());

        if (!parser.Read())
        {
            yield return new DataTable();
            yield break;
        }

        var rawHeaders = parser.Record ?? Array.Empty<string>();
        var headers = rawHeaders.Select(h => h?.Trim() ?? "").ToArray();

        var used = new HashSet<string>(StringComparer.Ordinal);
        var colIndexes = new List<int>();
        var colNames = new List<string>();
        for (int i = 0; i < headers.Length; i++)
        {
            if (string.IsNullOrEmpty(headers[i])) continue; // drop unnamed columns, matching pandas' Unnamed:N filter
            var name = headers[i];
            var unique = name;
            var suffix = 1;
            while (!used.Add(unique)) unique = $"{name}_{suffix++}";
            colIndexes.Add(i);
            colNames.Add(unique);
        }

        DataTable MakeTable()
        {
            var t = new DataTable();
            foreach (var n in colNames) t.Columns.Add(n, typeof(object));
            return t;
        }

        var current = MakeTable();
        var yielded = false;

        while (parser.Read())
        {
            var record = parser.Record;
            if (record is null) continue;

            // Drop header rows repeated inside the file: cheap first-column check, then
            // confirm every column matches before dropping (mirrors iter_clean_chunks).
            if (colIndexes.Count > 0 && record.Length > colIndexes[0]
                && string.Equals(record[colIndexes[0]]?.Trim(), colNames[0], StringComparison.Ordinal))
            {
                var allMatch = true;
                for (int c = 0; c < colIndexes.Count; c++)
                {
                    var cell = colIndexes[c] < record.Length ? record[colIndexes[c]]?.Trim() : null;
                    if (!string.Equals(cell, colNames[c], StringComparison.Ordinal)) { allMatch = false; break; }
                }
                if (allMatch) continue;
            }

            var row = current.NewRow();
            for (int c = 0; c < colIndexes.Count; c++)
            {
                var srcIdx = colIndexes[c];
                row[c] = srcIdx < record.Length && record[srcIdx] is not null ? record[srcIdx] : DBNull.Value;
            }
            current.Rows.Add(row);

            if (current.Rows.Count >= chunkRows)
            {
                yield return current;
                yielded = true;
                current = MakeTable();
            }
        }

        if (current.Rows.Count > 0 || !yielded) yield return current;
    }

    /// <summary>Read an entire CSV file into one DataTable.</summary>
    public DataTable ReadCsvFile(string path)
    {
        var combined = ReadCsvChunks(path, int.MaxValue).First();
        return combined;
    }

    /// <summary>Concatenate multiple CSV files (same table, different sequences) into one DataTable.</summary>
    public DataTable ConcatFiles(IEnumerable<string> files)
    {
        var parts = new List<DataTable>();
        List<string>? refCols = null;

        foreach (var fp in files.OrderBy(GetSequenceNumber))
        {
            try
            {
                var frame = ReadCsvFile(fp);
                var frameCols = frame.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToList();

                if (refCols is null)
                {
                    refCols = frameCols;
                }
                else if (!new HashSet<string>(refCols).SetEquals(frameCols))
                {
                    throw new InvalidOperationException($"Column mismatch in {Path.GetFileName(fp)}");
                }
                parts.Add(frame);
            }
            catch (Exception e)
            {
                _logger.LogWarning("Failed to load {File}: {Error}", Path.GetFileName(fp), e.Message);
            }
        }

        if (parts.Count == 0) return new DataTable();

        var allCols = parts.SelectMany(p => p.Columns.Cast<DataColumn>().Select(c => c.ColumnName)).Distinct().ToList();
        var combined = new DataTable();
        foreach (var c in allCols) combined.Columns.Add(c, typeof(object));

        foreach (var part in parts)
        {
            foreach (DataRow row in part.Rows)
            {
                var newRow = combined.NewRow();
                foreach (var c in allCols)
                {
                    newRow[c] = part.Columns.Contains(c) ? row[c] : DBNull.Value;
                }
                combined.Rows.Add(newRow);
            }
        }
        return combined;
    }

    /// <summary>Load a column mapping CSV (db_col_name, csv_col_name) as a DataTable.</summary>
    public DataTable LoadColumnMapping(string mappingPath) => ReadCsvFile(mappingPath);

    /// <summary>Validate and align CSV columns with database table columns, using the db_col_name/csv_col_name mapping.</summary>
    public DataTable ValidateColumns(DataTable csvFrame, DataTable mapping, string tableName, List<string>? sqlColumns = null)
    {
        if (DbHelper is null)
        {
            _logger.LogError("Database connection not available");
            return csvFrame;
        }

        if (sqlColumns is null)
        {
            sqlColumns = GetTableColumns(tableName).Values.Select(c => c.Name).ToList();
        }
        if (sqlColumns.Count == 0)
        {
            _logger.LogError("Failed to get table columns for {Table}", tableName);
            return csvFrame;
        }

        var mappingColumns = new Dictionary<string, string>();
        var unmappedDbCols = new List<string>();
        foreach (DataRow row in mapping.Rows)
        {
            var csvCol = (row["csv_col_name"] as string ?? "").Trim();
            var dbCol = (row["db_col_name"] as string ?? "").Trim();
            if (csvCol.Length == 0) continue;
            mappingColumns[csvCol] = dbCol;
            if (dbCol.Length == 0) unmappedDbCols.Add(csvCol);
        }

        var renamed = new DataTable();
        var renamedNames = new List<string>();
        foreach (DataColumn col in csvFrame.Columns)
        {
            var target = mappingColumns.GetValueOrDefault(col.ColumnName, col.ColumnName);
            var unique = target;
            var suffix = 1;
            while (renamedNames.Contains(unique)) unique = $"{target}_{suffix++}";
            renamed.Columns.Add(unique, typeof(object));
            renamedNames.Add(unique);
        }
        for (int i = 0; i < csvFrame.Rows.Count; i++)
        {
            var newRow = renamed.NewRow();
            newRow.ItemArray = csvFrame.Rows[i].ItemArray;
            renamed.Rows.Add(newRow);
        }

        var dbSet = new HashSet<string>(sqlColumns);
        var csvSet = new HashSet<string>(renamedNames);
        var missingDbVsCsv = dbSet.Except(csvSet).OrderBy(x => x).ToList();
        var extraDbVsCsv = csvSet.Except(dbSet).OrderBy(x => x).ToList();

        if (missingDbVsCsv.Count > 0)
        {
            _logger.LogWarning("Missing in CSV - {Table}: {Columns}", tableName, string.Join(", ", missingDbVsCsv));
        }
        if (extraDbVsCsv.Count > 0)
        {
            var extraWithDbNames = extraDbVsCsv.SelectMany(col => string.IsNullOrEmpty(col) ? unmappedDbCols : new List<string> { col });
            _logger.LogWarning("Extra in CSV - {Table}: {Columns}", tableName, string.Join(", ", extraWithDbNames));
        }

        // Reindex to sqlColumns order, filling any missing column with null.
        var result = new DataTable();
        foreach (var col in sqlColumns) result.Columns.Add(col, typeof(object));
        foreach (DataRow row in renamed.Rows)
        {
            var newRow = result.NewRow();
            foreach (var col in sqlColumns)
            {
                newRow[col] = renamed.Columns.Contains(col) ? row[col] : DBNull.Value;
            }
            result.Rows.Add(newRow);
        }
        return result;
    }

    /// <summary>Convert DataTable columns to their appropriate SQL types, coercing and truncating as needed.</summary>
    public DataTable CleanFrame(DataTable frame, Dictionary<string, ColumnInfo> dbColumns)
    {
        var truncationWarnings = new List<string>();

        foreach (DataColumn column in frame.Columns)
        {
            var colName = column.ColumnName;
            var colInfo = dbColumns.GetValueOrDefault(colName.ToLowerInvariant());
            var dbType = colInfo?.DataType.ToLowerInvariant() ?? "";
            var maxLength = colInfo?.MaxLength;

            try
            {
                for (int i = 0; i < frame.Rows.Count; i++)
                {
                    var row = frame.Rows[i];
                    var raw = row[column];
                    var text = raw == DBNull.Value || raw is null ? null : raw.ToString();

                    if (dbType.Contains("int"))
                    {
                        row[column] = text != null && long.TryParse(text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var iv)
                            ? iv : (object)DBNull.Value;
                    }
                    else if (dbType.Contains("float") || dbType.Contains("decimal") || dbType.Contains("numeric") || dbType.Contains("money"))
                    {
                        row[column] = text != null && decimal.TryParse(text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var dv)
                            ? dv : (object)DBNull.Value;
                    }
                    else if (dbType.Contains("nvarchar") || dbType.Contains("varchar") || dbType.Contains("char"))
                    {
                        if (text is null)
                        {
                            row[column] = DBNull.Value;
                        }
                        else
                        {
                            var value = text;
                            if (maxLength is int max && max > 0 && value.Length > max)
                            {
                                truncationWarnings.Add($"Column {colName}: value truncated to {max} chars");
                                value = value[..max];
                            }
                            row[column] = value;
                        }
                    }
                    else if (dbType.Contains("bit"))
                    {
                        row[column] = text != null && TryParseBit(text, out var bv) ? bv : (object)DBNull.Value;
                    }
                    else if (dbType.Contains("datetime"))
                    {
                        row[column] = text != null && TryParseFlexibleDate(text, out var dtv) ? dtv : (object)DBNull.Value;
                    }
                    else if (dbType.Contains("date"))
                    {
                        row[column] = text != null && TryParseFlexibleDate(text, out var dv2) ? DateOnly.FromDateTime(dv2) : (object)DBNull.Value;
                    }
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning("Failed to convert column {Column} to {DbType}: {Error}", colName, dbType, e.Message);
            }
        }

        foreach (var warning in DedupeCounts(truncationWarnings))
        {
            _logger.LogWarning("{Warning}", warning);
        }
        return frame;
    }

    private static IEnumerable<string> DedupeCounts(List<string> perValueWarnings)
    {
        // Collapse "Column X: value truncated..." x N into one summary line per column,
        // matching the Python original's per-column truncation count.
        return perValueWarnings
            .GroupBy(w => w.Split(':')[0])
            .Select(g => $"{g.Key}: {g.Count()} values truncated to {ExtractMax(g.First())} chars");

        static string ExtractMax(string sample)
        {
            var match = Regex.Match(sample, @"truncated to (\d+) chars");
            return match.Success ? match.Groups[1].Value : "?";
        }
    }

    private static bool TryParseBit(string text, out bool value)
    {
        var t = text.Trim();
        if (t is "1" or "true" or "True" or "TRUE" or "Y" or "y") { value = true; return true; }
        if (t is "0" or "false" or "False" or "FALSE" or "N" or "n") { value = false; return true; }
        value = false;
        return false;
    }

    private static bool TryParseFlexibleDate(string text, out DateTime value)
        => DateTime.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    /// <summary>Get the row count of a table, or -1 on failure.</summary>
    public long GetRowCount(string tableName)
    {
        if (DbHelper is null)
        {
            _logger.LogError("Database connection not available");
            return -1;
        }
        try
        {
            var result = DbHelper.ExecuteQuery($"SELECT COUNT(*) FROM {tableName}");
            return result.Rows.Count > 0 ? Convert.ToInt64(result.Rows[0][0]) : 0;
        }
        catch (Exception e)
        {
            _logger.LogWarning("Failed to get row count for {Table}: {Error}", tableName, e.Message);
            return -1;
        }
    }

    /// <summary>All possible financial column names across every configured table, plus fixed migration-summary columns.</summary>
    public List<string> GetAllPossibleFinancialColumns()
    {
        var allColumns = new HashSet<string>();
        if (Config != null)
        {
            foreach (var (_, node) in Config.StagingMetrics)
            {
                var tableConfig = node?.AsObject();
                var metrics = tableConfig?["metrics"]?.AsArray();
                if (metrics != null)
                {
                    foreach (var metricNode in metrics)
                    {
                        var resultColumn = (string?)metricNode?.AsObject()?["result_column"];
                        if (!string.IsNullOrEmpty(resultColumn)) allColumns.Add(resultColumn.ToLowerInvariant());
                    }
                }
                else if (tableConfig != null)
                {
                    foreach (var (metricName, _) in tableConfig)
                    {
                        if (metricName != "base_config") allColumns.Add(metricName.ToLowerInvariant());
                    }
                }
            }
        }

        foreach (var col in new[]
        {
            "total_debt", "total_costs", "total_paid", "total_overpayments",
            "total_outstanding", "total_commission", "total_interest",
        })
        {
            allColumns.Add(col);
        }

        return allColumns.OrderBy(c => c).ToList();
    }

    /// <summary>Calculate financial summary metrics for a whole-table frame (non-streaming path).</summary>
    public Dictionary<string, double> CalculateFinancials(DataTable frame, string tableName)
    {
        var tableConfig = Config?.StagingMetrics[tableName.ToUpperInvariant()]?.AsObject();
        var accumulator = new FinancialAccumulator(tableConfig, tableName, _logger);
        accumulator.Update(frame);
        return accumulator.Result();
    }

    // ------------------------------------------------------------------
    // Streaming load path
    // ------------------------------------------------------------------

    /// <summary>Stream one table's files as cleaned, table-aligned chunks. Column metadata and mapping are resolved once.</summary>
    public IEnumerable<DataTable> IterCleanChunks(List<string> files, string tableName, int chunkRows = 50000)
    {
        var dbColumns = GetTableColumns(tableName);
        var sqlColumns = dbColumns.Values.Select(c => c.Name).ToList();

        DataTable? mappingFrame = null;
        var mappingPath = Path.Combine("column mapping", $"{tableName}.csv");
        if (File.Exists(mappingPath))
        {
            try { mappingFrame = LoadColumnMapping(mappingPath); }
            catch (Exception e) { _logger.LogWarning("Failed to load column mapping for {Table}: {Error}", tableName, e.Message); }
        }

        foreach (var filePath in files.OrderBy(GetSequenceNumber))
        {
            foreach (var rawChunk in ReadCsvChunks(filePath, chunkRows))
            {
                if (rawChunk.Rows.Count == 0) continue;
                var chunk = rawChunk;
                if (mappingFrame != null) chunk = ValidateColumns(chunk, mappingFrame, tableName, sqlColumns);
                if (dbColumns.Count > 0) chunk = CleanFrame(chunk, dbColumns);
                yield return chunk;
            }
        }
    }

    /// <summary>Stream a table's files straight into staging, with bounded memory.</summary>
    public StagingLoadResult LoadStagingFileGroup(List<string> files, string tableName, int chunkRows = 50000, bool? useBcp = null)
    {
        if (DbHelper is null)
        {
            throw new InvalidOperationException("LoadStagingFileGroup requires a database connection");
        }

        var resolvedUseBcp = useBcp ?? (PreferBcp && DbHelper.BcpAvailable());
        if (useBcp == true && !DbHelper.BcpAvailable())
        {
            _logger.LogWarning("{Table}: bcp requested but unavailable; using the SqlBulkCopy sink", tableName);
            resolvedUseBcp = false;
        }

        var tableConfig = Config?.StagingMetrics[tableName.ToUpperInvariant()]?.AsObject();
        var accumulator = new FinancialAccumulator(tableConfig, tableName, _logger);
        int rowsRead = 0, rowsInserted = 0, chunks = 0;
        var success = true;
        var errorMessage = "";
        var start = DateTime.UtcNow;

        if (resolvedUseBcp)
        {
            IEnumerable<DataTable> TrackedChunks()
            {
                foreach (var chunk in IterCleanChunks(files, tableName, chunkRows))
                {
                    rowsRead += chunk.Rows.Count;
                    chunks++;
                    accumulator.Update(chunk);
                    yield return chunk;
                    if (chunks % 10 == 0) GC.Collect();
                }
            }

            (success, rowsInserted) = DbHelper.BulkInsertViaBcp(TrackedChunks(), tableName);
            if (!success) errorMessage = "bcp load failed or rejected rows";
        }
        else
        {
            foreach (var chunk in IterCleanChunks(files, tableName, chunkRows))
            {
                chunks++;
                rowsRead += chunk.Rows.Count;
                accumulator.Update(chunk);

                var (ok, inserted) = DbHelper.BulkInsertFrame(chunk, tableName);
                rowsInserted += inserted;
                if (!ok)
                {
                    success = false;
                    errorMessage = $"insert failed on chunk {chunks}";
                    _logger.LogError("{Table}: {Error}; aborting stream", tableName, errorMessage);
                    break;
                }

                if (chunks % 10 == 0) GC.Collect();
            }
        }

        var elapsed = (DateTime.UtcNow - start).TotalSeconds;
        if (rowsRead != rowsInserted && success)
        {
            success = false;
            errorMessage = $"reconciliation mismatch: read {rowsRead}, inserted {rowsInserted}";
            _logger.LogError("{Table}: {Error}", tableName, errorMessage);
        }

        _logger.LogInformation(
            "{Table}: streamed {Chunks} chunk(s), read {RowsRead}, inserted {RowsInserted} in {Elapsed:F1}s",
            tableName, chunks, rowsRead, rowsInserted, elapsed);

        return new StagingLoadResult
        {
            Success = success,
            RowsRead = rowsRead,
            RowsInserted = rowsInserted,
            Chunks = chunks,
            DurationSeconds = Math.Round(elapsed, 2),
            FinancialSummary = accumulator.Result(),
            ErrorMessage = errorMessage,
        };
    }

    /// <summary>Group files by their target table name.</summary>
    public Dictionary<string, List<string>> GroupFilesByTable(IEnumerable<string> files)
    {
        var groups = new Dictionary<string, List<string>>();
        foreach (var file in files)
        {
            var (_, tableName, _) = MatchFile(file);
            if (tableName != null)
            {
                if (!groups.TryGetValue(tableName, out var list))
                {
                    list = new List<string>();
                    groups[tableName] = list;
                }
                list.Add(file);
            }
            else
            {
                _logger.LogWarning("Could not determine table for file: {File}", Path.GetFileName(file));
            }
        }
        return groups;
    }

    /// <summary>Process a group of staging files (same table, different sequences) into a single cleaned DataTable (non-streaming path).</summary>
    public DataTable? ProcessStagingFileGroup(List<string> files, string tableName)
    {
        try
        {
            var combined = ConcatFiles(files);
            if (combined.Rows.Count == 0)
            {
                _logger.LogWarning("{Table} has no data to process", tableName);
                return null;
            }

            // Table name is re-derived from the first file, matching the Python original
            // (the tableName parameter is effectively only a fallback label until this point).
            var firstFile = files[0];
            var (_, matchedTableName, _) = MatchFile(firstFile);
            if (matchedTableName is null)
            {
                _logger.LogError("Could not determine table name for {File}", firstFile);
                return null;
            }
            tableName = matchedTableName;

            _logger.LogInformation("Processing {Count} files for table {Table}", files.Count, tableName);

            var dbColumns = GetTableColumns(tableName);
            var sqlColumns = dbColumns.Values.Select(c => c.Name).ToList();

            var mappingPath = Path.Combine("column mapping", $"{tableName}.csv");
            if (File.Exists(mappingPath))
            {
                try
                {
                    var mapping = LoadColumnMapping(mappingPath);
                    combined = ValidateColumns(combined, mapping, tableName, sqlColumns);
                    _logger.LogInformation("Applied column mapping for {Table}", tableName);
                }
                catch (Exception e)
                {
                    _logger.LogWarning("Failed to apply column mapping for {Table}: {Error}", tableName, e.Message);
                }
            }

            if (dbColumns.Count > 0) combined = CleanFrame(combined, dbColumns);

            _logger.LogInformation("Processed {Count} rows for {Table}", combined.Rows.Count, tableName);
            return combined;
        }
        catch (Exception e)
        {
            _logger.LogError("Error processing staging file group: {Error}", e.Message);
            return null;
        }
    }

    /// <summary>Clean up resources — only close connections this instance created.</summary>
    public void Cleanup()
    {
        if (Config != null && _ownsConfig)
        {
            Config.Cleanup();
            _logger.LogInformation("StagingProcessor closed own config connection");
        }
        else if (Config != null)
        {
            _logger.LogDebug("StagingProcessor using shared config - not closing");
        }

        if (DbHelper != null && _ownsDbConnection)
        {
            DbHelper.CloseConnections();
            _logger.LogInformation("StagingProcessor closed own database connection");
        }
        else if (DbHelper != null)
        {
            _logger.LogDebug("StagingProcessor using shared database connection - not closing");
        }
    }
}
