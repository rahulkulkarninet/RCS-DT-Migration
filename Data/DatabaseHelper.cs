using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Data;

/// <summary>
/// Database connection, query and bulk-load helper for the RCS-&gt;DT migration.
/// Ported from db_manager.py. Notable behavioural difference from the Python
/// original: Microsoft.Data.SqlClient replaces the separate pyodbc + SQLAlchemy
/// connections the Python code used (both were just ODBC drivers to the same
/// SQL Server, so one connection type covers both roles here).
/// </summary>
public class DatabaseHelper : IDisposable
{
    // --- bcp sink ------------------------------------------------------
    // bcp binds nothing client-side, so declared column widths don't matter and
    // throughput isn't limited by per-row client work. Terminators are control
    // characters that cannot occur in CSV-sourced text, so embedded commas,
    // quotes and newlines need no escaping. Values containing them are
    // sanitised and reported rather than silently corrupting the row layout.
    private const string BcpFieldTerminator = "\x1f"; // ASCII unit separator
    private const string BcpRowTerminator = "\x1e";   // ASCII record separator
    private const string BcpCodePage = "65001";       // UTF-8
    private const int BcpBatchSize = 10000;           // -b: commit granularity
    private const int BcpMaxErrors = 10;               // -m: abort after this many rejected rows

    // --- Transient fault handling ---------------------------------------
    // Azure SQL Database disconnects and throttles as normal operation, so
    // every call needs retry. Codes below are the documented retryable set
    // plus deadlock.
    private static readonly HashSet<int> TransientErrorCodes = new()
    {
        4060, 4221, 40197, 40501, 40613, 40143, 49918, 49919, 49920,
        10928, 10929, 10053, 10054, 10060, 11001, 233, 64, 20, 1205, 3960, 8645,
    };
    private static readonly HashSet<string> TransientSqlStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "08S01", "08001", "08003", "08006", "40001", "40197", "HYT00", "HYT01",
    };
    private static readonly string[] TransientMessageTokens =
    {
        "timeout", "connection is closed", "connection was recovered",
        "transport-level error", "semaphore timeout", "not currently available",
        "please retry", "too many operations", "deadlock",
    };
    private const int DefaultRetryAttempts = 5;

    // --- Azure SQL detection ---------------------------------------------
    // Auth method is derived from the server hostname, not the environment
    // name string, so a new environment (e.g. testse) gets the right auth
    // automatically instead of silently falling through to trusted/Windows
    // auth the way a hardcoded `environment == "uat"` check would.
    private static readonly string[] AzureSqlHostSuffixes =
    {
        ".database.windows.net",
        ".database.chinacloudapi.cn",
        ".database.usgovcloudapi.net",
        ".datawarehouse.fabric.microsoft.com",
        ".database.fabric.microsoft.com",
    };

    private static bool IsAzureSql(string server)
    {
        var host = (server ?? "").Trim().ToLowerInvariant();
        if (host.StartsWith("tcp:")) host = host[4..];
        host = host.Split(',', 2)[0].Trim();
        return AzureSqlHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal));
    }

    private bool IsAzure() => IsAzureSql(_config["SERVER"]);

    // --- sqlcmd binary resolution -----------------------------------------
    // Service-principal auth (--authentication-method ActiveDirectoryServicePrincipal)
    // is only supported by go-sqlcmd, not the classic ODBC-bundled sqlcmd, and
    // installing go-sqlcmd does not displace the classic build on PATH.
    private static readonly string[] GoSqlcmdPaths =
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "sqlcmd", "sqlcmd.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "sqlcmd", "sqlcmd.exe"),
    };

    private string? _sqlcmdPath;
    private bool? _sqlcmdIsGo;

    private string ResolveSqlcmdExecutable()
    {
        if (_sqlcmdPath != null) return _sqlcmdPath;
        var overridePath = Environment.GetEnvironmentVariable("SQLCMD_PATH");
        _sqlcmdPath = (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            ? overridePath
            : GoSqlcmdPaths.FirstOrDefault(File.Exists) ?? "sqlcmd";
        return _sqlcmdPath;
    }

    private bool IsGoSqlcmd()
    {
        if (_sqlcmdIsGo.HasValue) return _sqlcmdIsGo.Value;
        try
        {
            var psi = new ProcessStartInfo(ResolveSqlcmdExecutable(), "--version")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit(30000);
            // go-sqlcmd prints a bare semver ("1.4.0"); classic sqlcmd prints
            // "Microsoft (R) SQL Server Command Line Tool Version 13...".
            _sqlcmdIsGo = Regex.IsMatch(stdout.Trim(), @"^\d+\.\d+\.\d+")
                          && !stdout.Contains("Command Line Tool", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e)
        {
            _logger.LogDebug("sqlcmd version probe failed: {Error}", e.Message);
            _sqlcmdIsGo = false;
        }
        return _sqlcmdIsGo.Value;
    }

    /// <summary>Mask credential values in a command-line arg list before it is ever logged.</summary>
    private static List<string> RedactSensitiveArgs(IReadOnlyList<string> args)
    {
        var redacted = new List<string>(args.Count);
        var sensitiveTokens = new[] { "password", "pwd", "client_secret", "secret" };
        for (int i = 0; i < args.Count; i++)
        {
            var isValueAfterDashP = i > 0 && string.Equals(args[i - 1], "-P", StringComparison.Ordinal);
            var looksSensitive = sensitiveTokens.Any(tok => args[i].Contains(tok, StringComparison.OrdinalIgnoreCase));
            redacted.Add(isValueAfterDashP || looksSensitive ? "***" : args[i]);
        }
        return redacted;
    }

    private readonly string _environment;
    private readonly string _configPath;
    private readonly Dictionary<string, string> _config;

    /// <summary>Loaded environment config (SERVER, DATABASE, NETWORK_SERVER, NETWORK_SHARE, USERNAME).</summary>
    public IReadOnlyDictionary<string, string> Config => _config;
    private readonly ILogger _logger;

    private SqlConnection? _connection;
    private DateTime _lastActivity = DateTime.UtcNow;
    private readonly TimeSpan _connectionTimeout = TimeSpan.FromMinutes(15);

    private readonly Dictionary<(string schema, string table), Dictionary<string, int?>> _columnWidthCache = new();
    private bool? _bcpAvailable;

    // sqlcmd timeouts. Idle-based, because file 76's loops legitimately run for
    // hours at volume while PRINTing a heartbeat every 1000 iterations.
    // SqlcmdMaxTotal = null means no absolute cap for file execution.
    public int SqlcmdIdleTimeoutSeconds { get; set; } = 900; // 15 minutes of total silence
    public int? SqlcmdMaxTotalSeconds { get; set; }

    public DatabaseHelper(string environment, ILogger logger, string? configPath = null)
    {
        _environment = environment.ToLowerInvariant();
        _logger = logger;
        _configPath = configPath ?? Path.Combine(AppContext.BaseDirectory, "config");
        _config = LoadConfig();
    }

    public string GetCurrentUsername()
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c whoami /upn")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                return output;
            }
            throw new InvalidOperationException($"whoami /upn exited {process.ExitCode}");
        }
        catch (Exception e)
        {
            _logger.LogWarning("whoami /upn failed: {Error}, falling back to Environment.UserName", e.Message);
            var fallback = Environment.UserName;
            if (string.IsNullOrWhiteSpace(fallback))
            {
                throw new InvalidOperationException("Unable to determine current username");
            }
            return fallback;
        }
    }

    private Dictionary<string, string> LoadConfig()
    {
        var envFile = Path.Combine(_configPath, $"{_environment}.env");
        if (!File.Exists(envFile))
        {
            throw new FileNotFoundException($"Environment file not found: {envFile}");
        }

        var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in File.ReadAllLines(envFile))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var idx = line.IndexOf('=');
            if (idx < 0) continue;
            var key = line[..idx].Trim();
            var value = line[(idx + 1)..].Trim();
            parsed[key] = value;
        }

        var config = new Dictionary<string, string>
        {
            ["SERVER"] = parsed.GetValueOrDefault("SERVER", ""),
            ["DATABASE"] = parsed.GetValueOrDefault("DATABASE", ""),
            ["NETWORK_SERVER"] = parsed.GetValueOrDefault("NETWORK_SERVER", ""),
            ["NETWORK_SHARE"] = parsed.GetValueOrDefault("NETWORK_SHARE", ""),
            ["CLIENT_ID"] = parsed.GetValueOrDefault("CLIENT_ID", ""),
            ["CLIENT_SECRET"] = parsed.GetValueOrDefault("CLIENT_SECRET", ""),
            ["BCP_DSN"] = parsed.GetValueOrDefault("BCP_DSN", ""),
            ["USERNAME"] = "",
        };

        if (string.IsNullOrEmpty(config["SERVER"]))
        {
            throw new InvalidOperationException($"SERVER not found in {envFile}");
        }
        if (string.IsNullOrEmpty(config["DATABASE"]))
        {
            throw new InvalidOperationException($"DATABASE not found in {envFile}");
        }

        // Azure SQL requires an Entra service principal (interactive MFA auth
        // doesn't work for unattended runs); on-prem/trusted environments don't.
        if (IsAzureSql(config["SERVER"]))
        {
            if (string.IsNullOrEmpty(config["CLIENT_ID"]))
            {
                throw new InvalidOperationException(
                    $"CLIENT_ID not found in {envFile}; required for Azure SQL server {config["SERVER"]}");
            }
            if (string.IsNullOrEmpty(config["CLIENT_SECRET"]))
            {
                throw new InvalidOperationException(
                    $"CLIENT_SECRET not found in {envFile}; required for Azure SQL server {config["SERVER"]}");
            }
        }

        return config;
    }

    private string GetConnectionString()
    {
        var server = _config["SERVER"];
        var database = _config["DATABASE"];

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = database,
            Encrypt = true,
        };

        if (IsAzure())
        {
            // Entra service principal - non-interactive, works for unattended runs.
            builder.UserID = _config["CLIENT_ID"];
            builder.Password = _config["CLIENT_SECRET"];
            builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryServicePrincipal;
            builder.TrustServerCertificate = false; // Azure presents a publicly trusted cert
        }
        else
        {
            // On-prem/dev with trusted/integrated connection.
            builder.IntegratedSecurity = true;
            builder.TrustServerCertificate = true; // self-signed on-prem certs
        }

        return builder.ConnectionString;
    }

    private void RefreshConnectionIfNeeded()
    {
        if (DateTime.UtcNow - _lastActivity > _connectionTimeout)
        {
            _logger.LogInformation("Refreshing database connection due to timeout");
            CloseConnections();
        }
        _lastActivity = DateTime.UtcNow;
    }

    private SqlConnection GetOpenConnection()
    {
        RefreshConnectionIfNeeded();
        if (_connection is null || _connection.State != ConnectionState.Open)
        {
            _connection?.Dispose();
            _connection = new SqlConnection(GetConnectionString());
            _connection.Open();
            _logger.LogInformation("Database connection established to {Environment} environment", _environment);
        }
        return _connection;
    }

    /// <summary>
    /// Expose the open shared connection for callers that need explicit, fine-grained
    /// transaction control (e.g. per-file transactions with a checkpoint write inside each).
    /// Mirrors how the Python original reached into db_helper.pyodbc_connection directly.
    /// </summary>
    public SqlConnection GetConnection() => GetOpenConnection();

    /// <summary>Execute a SELECT query and return the results as a DataTable.</summary>
    public DataTable ExecuteQuery(string query, IDictionary<string, object?>? parameters = null)
    {
        try
        {
            var conn = GetOpenConnection();
            using var cmd = new SqlCommand(query, conn);
            if (parameters != null)
            {
                foreach (var (key, value) in parameters)
                {
                    cmd.Parameters.AddWithValue($"@{key}", value ?? DBNull.Value);
                }
            }

            var table = new DataTable();
            using var adapter = new SqlDataAdapter(cmd);
            adapter.Fill(table);

            _lastActivity = DateTime.UtcNow;
            return table;
        }
        catch (Exception e)
        {
            _logger.LogError("Query execution failed: {Error}", e.Message);
            throw;
        }
    }

    /// <summary>Execute an INSERT/UPDATE/DELETE query and return affected rows.</summary>
    public int ExecuteNonQuery(string query, IDictionary<string, object?>? parameters = null)
    {
        try
        {
            var conn = GetOpenConnection();
            using var cmd = new SqlCommand(query, conn);
            if (parameters != null)
            {
                foreach (var (key, value) in parameters)
                {
                    cmd.Parameters.AddWithValue($"@{key}", value ?? DBNull.Value);
                }
            }

            var affected = cmd.ExecuteNonQuery();
            _lastActivity = DateTime.UtcNow;
            return affected;
        }
        catch (Exception e)
        {
            _logger.LogError("Non-query execution failed: {Error}", e.Message);
            throw;
        }
    }

    /// <summary>Run several non-query statements in one transaction; rolls back and returns false on any failure.</summary>
    public bool ExecuteBatchInTransaction(IEnumerable<string> statements, string? statementDescription = null)
    {
        var conn = GetOpenConnection();
        using var transaction = conn.BeginTransaction();
        try
        {
            foreach (var statement in statements)
            {
                using var cmd = new SqlCommand(statement, conn, transaction);
                cmd.ExecuteNonQuery();
            }
            transaction.Commit();
            _lastActivity = DateTime.UtcNow;
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError("{Description} failed, rolling back: {Error}", statementDescription ?? "Batch", e.Message);
            try { transaction.Rollback(); } catch { /* connection may already be broken */ }
            return false;
        }
    }

    // ------------------------------------------------------------------
    // sqlcmd execution (for master files / GO-batch scripts)
    // ------------------------------------------------------------------

    public (bool success, string output) ExecuteSqlcmd(
        string sqlScript,
        IDictionary<string, string>? variables = null,
        IEnumerable<string>? additionalArgs = null,
        int? idleTimeoutSeconds = null,
        int? maxTotalSeconds = null,
        Action<string>? progressCallback = null)
    {
        try
        {
            var server = _config["SERVER"];
            var database = _config["DATABASE"];

            var cmd = new List<string> { "-S", server, "-d", database };
            if (IsAzure())
            {
                if (!IsGoSqlcmd())
                {
                    var msg = $"sqlcmd cannot authenticate to Azure SQL ({server}): go-sqlcmd is required for " +
                              "ActiveDirectoryServicePrincipal auth. Install go-sqlcmd (or set SQLCMD_PATH) - " +
                              $"resolved binary is '{ResolveSqlcmdExecutable()}'.";
                    _logger.LogError("{Error}", msg);
                    return (false, msg);
                }
                // Password goes via SQLCMDPASSWORD (an env var read by sqlcmd itself),
                // not an argv -P, so it never appears in ArgumentList or any process listing.
                Environment.SetEnvironmentVariable("SQLCMDPASSWORD", _config["CLIENT_SECRET"]);
                cmd.AddRange(new[] { "--authentication-method", "ActiveDirectoryServicePrincipal", "-U", _config["CLIENT_ID"] });
            }
            else
            {
                cmd.Add("-E"); // Windows authentication
            }
            cmd.AddRange(new[] { "-I", "-l", "30", "-t", "0" });

            if (additionalArgs != null)
            {
                cmd.AddRange(additionalArgs);
            }

            if (variables != null)
            {
                foreach (var (key, value) in variables)
                {
                    cmd.AddRange(new[] { "-v", $"{key}={value}" });
                }
            }

            bool isFile = File.Exists(sqlScript);
            if (isFile)
            {
                _logger.LogInformation("Executing SQL file: {File}", sqlScript);
                cmd.AddRange(new[] { "-i", sqlScript });
            }
            else
            {
                if ((sqlScript.EndsWith(".sql") || sqlScript.Contains('\\') || sqlScript.Contains('/'))
                    && !File.Exists(sqlScript))
                {
                    _logger.LogWarning("SQL script appears to be a file path but file not found: {Script}", sqlScript);
                    return (false, $"SQL file not found: {sqlScript}");
                }
                _logger.LogInformation("Executing SQL content directly");
                cmd.AddRange(new[] { "-Q", sqlScript });
            }

            idleTimeoutSeconds ??= isFile ? SqlcmdIdleTimeoutSeconds : 300;
            maxTotalSeconds ??= isFile ? SqlcmdMaxTotalSeconds : 600;

            _logger.LogInformation(
                "Starting SQLCMD execution (idle timeout: {Idle}s{Cap})...",
                idleTimeoutSeconds,
                maxTotalSeconds is int cap ? $", hard cap: {cap}s" : ", no hard cap");

            var (success, output, elapsed) = RunSqlcmdStreamed(
                cmd, idleTimeoutSeconds.Value, maxTotalSeconds, progressCallback);

            if (success)
            {
                _logger.LogInformation("SQLCMD execution completed successfully in {Elapsed:F2}s", elapsed);
                var errorLines = output.Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => (l.Contains("error", StringComparison.OrdinalIgnoreCase)
                                 || l.Contains("failed", StringComparison.OrdinalIgnoreCase)
                                 || l.Contains("exception", StringComparison.OrdinalIgnoreCase))
                                && !l.Contains("error: 0", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (errorLines.Count > 0)
                {
                    _logger.LogWarning("Potential issues found in output:");
                    foreach (var line in errorLines.Take(5))
                    {
                        _logger.LogWarning("  {Line}", line);
                    }
                }
            }
            else
            {
                _logger.LogError("SQLCMD execution failed in {Elapsed:F2}s", elapsed);
                _logger.LogError("Error output: {Output}...", output.Length > 500 ? output[..500] : output);

                var lower = output.ToLowerInvariant();
                if (lower.Contains("login failed")) _logger.LogError("Authentication failure detected");
                else if (lower.Contains("incorrect syntax")) _logger.LogError("SQL syntax error detected");
                else if (lower.Contains("cannot open") && lower.Contains("file")) _logger.LogError("File access error detected");
                else if (lower.Contains("timeout")) _logger.LogError("Timeout error detected");
            }

            return (success, output);
        }
        catch (Exception e)
        {
            var errorMsg = $"SQLCMD execution error: {e.Message}";
            _logger.LogError("{Error}", errorMsg);
            return (false, errorMsg);
        }
    }

    public (bool success, string output) ExecuteSqlcmdWithRetry(
        string sqlScript,
        IDictionary<string, string>? variables = null,
        IEnumerable<string>? additionalArgs = null,
        int maxRetries = 3)
    {
        string? lastError = null;
        var additionalArgsList = additionalArgs?.ToList();

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            _logger.LogInformation("SQLCMD execution attempt {Attempt}/{Max}", attempt, maxRetries);
            var (success, output) = ExecuteSqlcmd(sqlScript, variables, additionalArgsList);

            if (success)
            {
                if (attempt > 1) _logger.LogInformation("SQLCMD succeeded on attempt {Attempt}", attempt);
                return (success, output);
            }

            lastError = output;
            string[] retryableErrors = { "timeout", "connection", "network", "transient", "deadlock", "lock timeout", "server is not available" };
            bool isRetryable = retryableErrors.Any(e => output.Contains(e, StringComparison.OrdinalIgnoreCase));

            if (!isRetryable || attempt == maxRetries)
            {
                _logger.LogError("SQLCMD failed (attempt {Attempt}): {Output}...", attempt, output.Length > 200 ? output[..200] : output);
                if (!isRetryable) _logger.LogError("Error is not retryable, aborting");
                break;
            }

            var waitSeconds = attempt * 2;
            _logger.LogWarning("Retryable error on attempt {Attempt}, waiting {Wait}s before retry", attempt, waitSeconds);
            Thread.Sleep(TimeSpan.FromSeconds(waitSeconds));
        }

        return (false, lastError ?? "All retry attempts failed");
    }

    private (int cpuMs, int reads)? ServerSideActivity()
    {
        const string query = @"
            SELECT ISNULL(SUM(CAST(r.cpu_time AS BIGINT)), 0) AS cpu_ms,
                   ISNULL(SUM(CAST(r.logical_reads AS BIGINT)), 0) AS reads
            FROM sys.dm_exec_requests r
            JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
            WHERE s.program_name LIKE 'SQLCMD%'
              AND r.database_id = DB_ID()";
        try
        {
            using var connection = new SqlConnection(GetConnectionString());
            connection.Open();
            using var cmd = new SqlCommand(query, connection) { CommandTimeout = 15 };
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return (reader.GetInt32(0), reader.GetInt32(1));
        }
        catch (Exception e)
        {
            _logger.LogDebug("server-side activity probe failed: {Error}", e.Message);
            return null;
        }
    }

    private (bool success, string output, double elapsedSeconds) RunSqlcmdStreamed(
        List<string> cmdArgs,
        int idleTimeoutSeconds,
        int? maxTotalSeconds,
        Action<string>? progressCallback,
        bool monitorServer = true,
        int pollSeconds = 30)
    {
        var start = DateTime.UtcNow;
        var lines = new List<string>();
        var lastOutput = DateTime.UtcNow;
        var lastProgress = DateTime.UtcNow;
        (int cpuMs, int reads)? lastActivity = null;

        // The probe must run several times within the idle window, or the kill
        // fires before liveness is ever sampled.
        pollSeconds = Math.Max(2, Math.Min(pollSeconds, idleTimeoutSeconds / 3));
        var nextPoll = DateTime.UtcNow.AddSeconds(Math.Min(2, pollSeconds));
        string? timedOutReason = null;

        var psi = new ProcessStartInfo(ResolveSqlcmdExecutable())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in cmdArgs) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        var linesLock = new object();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (linesLock)
            {
                lastOutput = DateTime.UtcNow;
                lines.Add(e.Data);
            }
            if (e.Data.Trim().Length > 0)
            {
                var truncated = e.Data.Trim();
                if (truncated.Length > 200) truncated = truncated[..200];
                _logger.LogInformation("  sqlcmd | {Line}", truncated);
                try { progressCallback?.Invoke(e.Data); } catch { /* never let telemetry break the load */ }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (linesLock)
            {
                lastOutput = DateTime.UtcNow;
                lines.Add(e.Data);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        while (true)
        {
            if (process.WaitForExit(500)) break;
            var now = DateTime.UtcNow;

            if (monitorServer && now >= nextPoll)
            {
                nextPoll = now.AddSeconds(pollSeconds);
                var activity = ServerSideActivity();
                if (activity is not null)
                {
                    if (lastActivity is null || !activity.Equals(lastActivity))
                    {
                        lastProgress = now;
                        _logger.LogInformation(
                            "  sqlcmd still working after {Elapsed:F0}s (server cpu {Cpu:N0}ms, reads {Reads:N0})",
                            (now - start).TotalSeconds, activity.Value.cpuMs, activity.Value.reads);
                    }
                    lastActivity = activity;
                }
                else
                {
                    // Probe failed: unknown is not the same as stuck.
                    lastProgress = now;
                }
            }

            lock (linesLock)
            {
                if (lastOutput > lastProgress) lastProgress = lastOutput;
            }

            if ((now - lastProgress).TotalSeconds > idleTimeoutSeconds)
            {
                timedOutReason = $"no server-side progress or output for {idleTimeoutSeconds}s after {(now - start).TotalSeconds:F0}s; killing sqlcmd";
                break;
            }
            if (maxTotalSeconds is int cap && (now - start).TotalSeconds > cap)
            {
                timedOutReason = $"exceeded hard cap of {cap}s; killing sqlcmd";
                break;
            }
        }

        if (timedOutReason != null)
        {
            _logger.LogError("{Reason}", timedOutReason);
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            process.WaitForExit(5000);
            var elapsedTimeout = (DateTime.UtcNow - start).TotalSeconds;
            lock (linesLock)
            {
                lines.Add(timedOutReason);
                return (false, string.Join('\n', lines), elapsedTimeout);
            }
        }

        var elapsed = (DateTime.UtcNow - start).TotalSeconds;
        lock (linesLock)
        {
            return (process.ExitCode == 0, string.Join('\n', lines), elapsed);
        }
    }

    // ------------------------------------------------------------------
    // Transient-fault helpers
    // ------------------------------------------------------------------

    public static bool IsTransientError(Exception exc)
    {
        var seen = new HashSet<Exception>();
        Exception? cur = exc;
        while (cur != null && seen.Add(cur))
        {
            if (cur is SqlException sqlEx)
            {
                foreach (SqlError error in sqlEx.Errors)
                {
                    if (TransientErrorCodes.Contains(error.Number)) return true;
                }
                if (TransientSqlStates.Contains(sqlEx.State.ToString())) return true;
            }

            var textRepr = cur.ToString().ToLowerInvariant();
            if (TransientMessageTokens.Any(tok => textRepr.Contains(tok))) return true;

            foreach (Match match in Regex.Matches(textRepr, @"\d{4,5}"))
            {
                if (int.TryParse(match.Value, out var code) && TransientErrorCodes.Contains(code)) return true;
            }

            cur = cur.InnerException;
        }
        return false;
    }

    private T RunWithRetry<T>(Func<T> operation, string description, int maxAttempts = DefaultRetryAttempts)
    {
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return operation();
            }
            catch (OutOfMemoryException)
            {
                throw;
            }
            catch (Exception e)
            {
                if (attempt >= maxAttempts || !IsTransientError(e))
                {
                    throw;
                }
                var wait = Math.Min(Math.Pow(2, attempt - 1), 30);
                _logger.LogWarning(
                    "{Description}: transient {ExceptionType} on attempt {Attempt}/{Max}, retrying in {Wait}s: {Message}",
                    description, e.GetType().Name, attempt, maxAttempts, wait, e.Message.Length > 200 ? e.Message[..200] : e.Message);
                Thread.Sleep(TimeSpan.FromSeconds(wait));
                CloseConnections(); // a dropped connection must not poison the retry
            }
        }
        throw new InvalidOperationException("unreachable");
    }

    // ------------------------------------------------------------------
    // Bulk insert (SqlBulkCopy)
    // ------------------------------------------------------------------
    //
    // Unlike pyodbc's fast_executemany, SqlBulkCopy streams rows through the
    // TDS bulk-copy protocol rather than pre-allocating a client buffer sized
    // by each column's *declared* width, so the "declared width -> byte
    // budget" batching pyodbc needed to avoid a client-side OOM does not
    // apply here. BatchSize below only controls server-side commit
    // granularity (how much goes into one transaction/log flush at a time).

    public Dictionary<string, int?> GetDeclaredColumnWidths(string tableName, string schema = "dbo")
    {
        var cacheKey = (schema.ToLowerInvariant(), tableName.ToLowerInvariant());
        if (_columnWidthCache.TryGetValue(cacheKey, out var cached)) return cached;

        var widths = new Dictionary<string, int?>();
        try
        {
            var table = ExecuteQuery(
                "SELECT COLUMN_NAME, CHARACTER_MAXIMUM_LENGTH FROM INFORMATION_SCHEMA.COLUMNS " +
                "WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table",
                new Dictionary<string, object?> { ["schema"] = schema, ["table"] = tableName });
            foreach (DataRow row in table.Rows)
            {
                var length = row["CHARACTER_MAXIMUM_LENGTH"] == DBNull.Value ? (int?)null : Convert.ToInt32(row["CHARACTER_MAXIMUM_LENGTH"]);
                widths[(string)row["COLUMN_NAME"]] = length;
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning("Could not read declared widths for {Schema}.{Table}: {Error}", schema, tableName, e.Message);
        }

        _columnWidthCache[cacheKey] = widths;
        return widths;
    }

    /// <summary>Destination column names in physical (ordinal) order — needed by the bcp sink, which binds positionally.</summary>
    public List<string> GetTableColumnOrder(string tableName, string schema = "dbo")
    {
        var table = ExecuteQuery(
            "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY ORDINAL_POSITION",
            new Dictionary<string, object?> { ["schema"] = schema, ["table"] = tableName });
        return table.Rows.Cast<DataRow>().Select(r => (string)r["COLUMN_NAME"]).ToList();
    }

    /// <summary>
    /// Match source columns to destination columns case-insensitively, in destination
    /// order, filling any destination column absent from the source with DBNull.
    /// Mirrors db_manager.py's _align_frame_to_table.
    /// </summary>
    private DataTable AlignTableToDestination(DataTable source, List<string> destColumnsInOrder, string tableName)
    {
        var sourceByLower = source.Columns.Cast<DataColumn>()
            .ToDictionary(c => c.ColumnName.ToLowerInvariant(), c => c.ColumnName);

        var unmatchedSourceCols = source.Columns.Cast<DataColumn>()
            .Select(c => c.ColumnName)
            .Where(name => !destColumnsInOrder.Any(d => d.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (unmatchedSourceCols.Count > 0)
        {
            _logger.LogWarning(
                "{Table}: {Count} source column(s) not in the table, skipped: {Columns}{More}",
                tableName, unmatchedSourceCols.Count, string.Join(", ", unmatchedSourceCols.Take(10)),
                unmatchedSourceCols.Count > 10 ? "..." : "");
        }

        var aligned = new DataTable();
        foreach (var destCol in destColumnsInOrder) aligned.Columns.Add(destCol, typeof(object));

        foreach (DataRow sourceRow in source.Rows)
        {
            var newRow = aligned.NewRow();
            foreach (var destCol in destColumnsInOrder)
            {
                if (sourceByLower.TryGetValue(destCol.ToLowerInvariant(), out var sourceColName))
                {
                    newRow[destCol] = sourceRow[sourceColName];
                }
                else
                {
                    newRow[destCol] = DBNull.Value;
                }
            }
            aligned.Rows.Add(newRow);
        }
        return aligned;
    }

    /// <summary>Bulk insert a DataTable into a table using SqlBulkCopy, with automatic retry of transient faults.</summary>
    public (bool success, int rowsInserted) BulkInsertDataTable(
        DataTable data, string tableName, string schema = "dbo", int batchSize = 5000)
    {
        var totalRows = data.Rows.Count;
        if (totalRows == 0)
        {
            _logger.LogInformation("Nothing to insert for {Table} (empty table)", tableName);
            return (true, 0);
        }

        var destColumns = GetTableColumnOrder(tableName, schema);
        var aligned = destColumns.Count > 0 ? AlignTableToDestination(data, destColumns, tableName) : data;
        if (destColumns.Count > 0 && aligned.Columns.Count == 0)
        {
            _logger.LogError("No source columns match {Schema}.{Table}; nothing to insert", schema, tableName);
            return (false, 0);
        }

        var startTime = DateTime.UtcNow;
        try
        {
            RunWithRetry(() =>
            {
                var conn = GetOpenConnection();
                using var bulkCopy = new SqlBulkCopy(conn)
                {
                    DestinationTableName = $"[{schema}].[{tableName}]",
                    BatchSize = batchSize,
                    BulkCopyTimeout = 0,
                };
                foreach (DataColumn col in aligned.Columns)
                {
                    bulkCopy.ColumnMappings.Add(col.ColumnName, col.ColumnName);
                }
                bulkCopy.WriteToServer(aligned);
                return true;
            }, description: $"bulk insert into {tableName}");

            var elapsed = (DateTime.UtcNow - startTime).TotalSeconds;
            var rate = elapsed > 0 ? totalRows / elapsed : 0;
            _logger.LogInformation("Bulk insert completed for {Table} in {Elapsed:F2}s ({Rate:F0} rows/sec)", tableName, elapsed, rate);
            _lastActivity = DateTime.UtcNow;
            return (true, totalRows);
        }
        catch (Exception e)
        {
            _logger.LogError("Bulk insert failed for {Schema}.{Table}: {ExceptionType}: {Message}", schema, tableName, e.GetType().Name, e.Message);
            return (false, 0);
        }
    }

    /// <summary>Single entry point for DataTable inserts used by the migration flow (matches db_manager.py's bulk_insert_frame).</summary>
    public (bool success, int rowsInserted) BulkInsertFrame(DataTable data, string tableName, string schema = "dbo")
        => BulkInsertDataTable(data, tableName, schema);

    // ------------------------------------------------------------------
    // bcp sink
    // ------------------------------------------------------------------

    public bool BcpAvailable()
    {
        if (_bcpAvailable.HasValue) return _bcpAvailable.Value;
        try
        {
            var psi = new ProcessStartInfo("bcp", "-v") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit(30000);
            _bcpAvailable = process.ExitCode == 0 || stdout.Contains("bcp", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e)
        {
            _logger.LogDebug("bcp not available: {Error}", e.Message);
            _bcpAvailable = false;
        }
        return _bcpAvailable.Value;
    }

    /// <summary>
    /// Render one value for bcp character mode. Dates are emitted as unambiguous
    /// ISO-8601 so the server's DATEFORMAT cannot swap day and month — the worst
    /// failure mode for a financial migration, because it is silent.
    /// </summary>
    private static string FormatBcpValue(object? value)
    {
        if (value is null || value is DBNull) return "";
        switch (value)
        {
            case string s: return s;
            case bool b: return b ? "1" : "0";
            case DateTime dt:
                return dt.Millisecond != 0 || dt.TimeOfDay.Ticks % TimeSpan.TicksPerSecond != 0
                    ? dt.ToString("yyyyMMdd HH:mm:ss.ffffff")
                    : dt.ToString("yyyyMMdd HH:mm:ss");
            case DateOnly d: return d.ToString("yyyy-MM-dd");
            case int or long or short: return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            case float or double: return Convert.ToDouble(value).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            case decimal dec: return dec.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case byte[] bytes: return Encoding.UTF8.GetString(bytes);
            default: return value.ToString() ?? "";
        }
    }

    /// <summary>
    /// Write one or many DataTable chunks to a bcp-format data file, aligning each chunk to
    /// destColumnsInOrder and sanitising any terminator collisions. Chunks are written as they
    /// arrive, so the caller's source (e.g. a streamed CSV reader) is never fully materialised.
    /// </summary>
    private (int rows, int sanitised) WriteBcpFile(
        IEnumerable<DataTable> chunks, string path, List<string> destColumnsInOrder, string tableName)
    {
        int rows = 0, sanitised = 0;

        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        var lineBuilder = new StringBuilder();
        foreach (var chunk in chunks)
        {
            if (chunk is null || chunk.Rows.Count == 0) continue;
            var aligned = AlignTableToDestination(chunk, destColumnsInOrder, tableName);

            foreach (DataRow row in aligned.Rows)
            {
                lineBuilder.Clear();
                for (int i = 0; i < destColumnsInOrder.Count; i++)
                {
                    if (i > 0) lineBuilder.Append(BcpFieldTerminator);
                    var rendered = FormatBcpValue(row[i]);
                    if (rendered.Contains(BcpFieldTerminator) || rendered.Contains(BcpRowTerminator))
                    {
                        rendered = rendered.Replace(BcpFieldTerminator, " ").Replace(BcpRowTerminator, " ");
                        sanitised++;
                    }
                    lineBuilder.Append(rendered);
                }
                writer.Write(lineBuilder.ToString());
                writer.Write(BcpRowTerminator);
                rows++;
            }
        }

        if (sanitised > 0)
        {
            _logger.LogWarning("{Table}: replaced control characters in {Count} cell(s) that collided with bcp terminators", tableName, sanitised);
        }
        return (rows, sanitised);
    }

    private static int ParseBcpRowsCopied(string output)
    {
        var match = Regex.Match(output, @"(\d+)\s+rows copied", RegexOptions.IgnoreCase);
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    /// <summary>Load a DataTable into a table using the bcp utility (for very large loads where SqlBulkCopy throughput isn't enough).</summary>
    public (bool success, int rowsCopied) BulkInsertViaBcp(
        DataTable data, string tableName, string schema = "dbo",
        int batchSize = BcpBatchSize, string? tempDir = null, bool keepTemp = false)
        => BulkInsertViaBcp(new[] { data }, tableName, schema, batchSize, tempDir, keepTemp);

    /// <summary>
    /// Load a stream of DataTable chunks into a table using the bcp utility, for very large
    /// loads where SqlBulkCopy throughput isn't enough, or the source is being read incrementally
    /// (e.g. a chunked CSV reader) and must never be fully materialised in memory.
    /// </summary>
    public (bool success, int rowsCopied) BulkInsertViaBcp(
        IEnumerable<DataTable> chunks, string tableName, string schema = "dbo",
        int batchSize = BcpBatchSize, string? tempDir = null, bool keepTemp = false)
    {
        if (!BcpAvailable())
        {
            _logger.LogError("bcp utility not available");
            return (false, 0);
        }

        var workDir = Directory.CreateDirectory(
            Path.Combine(tempDir ?? Path.GetTempPath(), $"rcsbcp_{Guid.NewGuid():N}")).FullName;
        var dataPath = Path.Combine(workDir, $"{tableName}.dat");
        var errorPath = Path.Combine(workDir, $"{tableName}.err");

        try
        {
            var destColumns = GetTableColumnOrder(tableName, schema);
            var (rowsWritten, _) = WriteBcpFile(chunks, dataPath, destColumns, tableName);
            if (rowsWritten == 0)
            {
                _logger.LogInformation("Nothing to load into {Table} (no rows)", tableName);
                return (true, 0);
            }

            var sizeMb = new FileInfo(dataPath).Length / 1024.0 / 1024.0;
            _logger.LogInformation("bcp: wrote {Rows} rows ({SizeMb:F1} MB) for {Table}", rowsWritten, sizeMb, tableName);

            var cmdArgs = new List<string>
            {
                $"{schema}.[{tableName}]", "in", dataPath,
                "-c", "-C", BcpCodePage,
                "-t", BcpFieldTerminator, "-r", BcpRowTerminator,
                "-k", "-b", batchSize.ToString(), "-m", BcpMaxErrors.ToString(),
                "-e", errorPath, "-l", "30",
            };
            if (IsAzure())
            {
                // bcp cannot express service-principal auth via -U/-P/-G, so the
                // client id/secret are carried through a pre-configured ODBC DSN
                // whose Authentication is ActiveDirectoryServicePrincipal instead.
                var dsn = _config.GetValueOrDefault("BCP_DSN", "");
                if (string.IsNullOrEmpty(dsn))
                {
                    _logger.LogError(
                        "bcp cannot authenticate to Azure SQL ({Server}): BCP_DSN is not set. bcp cannot use a " +
                        "service principal via -G/-U/-P; create an ODBC DSN whose Authentication is " +
                        "ActiveDirectoryServicePrincipal and set BCP_DSN to its name.", _config["SERVER"]);
                    return (false, 0);
                }
                cmdArgs.AddRange(new[] { "-D", "-S", dsn, "-d", _config["DATABASE"], "-U", _config["CLIENT_ID"], "-P", _config["CLIENT_SECRET"] });
            }
            else
            {
                cmdArgs.AddRange(new[] { "-S", _config["SERVER"], "-d", _config["DATABASE"], "-T" });
            }

            var start = DateTime.UtcNow;
            var (exitCode, stdout, stderr) = RunWithRetry(() => RunProcess("bcp", cmdArgs), description: $"bcp load into {tableName}");
            var elapsed = (DateTime.UtcNow - start).TotalSeconds;

            var output = $"{stdout}\n{stderr}";
            var copied = ParseBcpRowsCopied(output);
            var rejected = Math.Max(0, rowsWritten - copied);

            if (exitCode != 0)
            {
                _logger.LogError("bcp failed for {Table} (exit {Code}): {Output}", tableName, exitCode, output.Length > 1000 ? output[..1000].Trim() : output.Trim());
                keepTemp = true;
                return (false, copied);
            }

            var rate = elapsed > 0 && copied > 0 ? copied / elapsed : 0;
            _logger.LogInformation("bcp loaded {Copied}/{Written} rows into {Table} in {Elapsed:F2}s ({Rate:F0} rows/sec)", copied, rowsWritten, tableName, elapsed, rate);
            _lastActivity = DateTime.UtcNow;

            if (rejected > 0)
            {
                _logger.LogError("{Table}: bcp rejected {Rejected} of {Written} row(s). Rejected rows and reasons kept at {ErrorPath}", tableName, rejected, rowsWritten, errorPath);
                keepTemp = true;
                return (false, copied);
            }

            return (true, copied);
        }
        catch (Exception e)
        {
            _logger.LogError("bcp load failed for {Schema}.{Table}: {ExceptionType}: {Message}", schema, tableName, e.GetType().Name, e.Message);
            return (false, 0);
        }
        finally
        {
            if (keepTemp)
            {
                _logger.LogInformation("bcp working files kept at {WorkDir}", workDir);
            }
            else
            {
                try { Directory.Delete(workDir, recursive: true); } catch { /* best effort cleanup */ }
            }
        }
    }

    private static (int exitCode, string stdout, string stderr) RunProcess(string fileName, List<string> args)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }

    // ------------------------------------------------------------------
    // Connection lifecycle / diagnostics
    // ------------------------------------------------------------------

    public Dictionary<string, bool> TestConnection()
    {
        var results = new Dictionary<string, bool> { ["sqlclient"] = false, ["sqlcmd"] = false };

        try
        {
            var conn = GetOpenConnection();
            using var cmd = new SqlCommand("SELECT 1", conn);
            cmd.ExecuteScalar();
            results["sqlclient"] = true;
            _logger.LogInformation("SqlClient connection test passed");
        }
        catch (Exception e)
        {
            _logger.LogError("SqlClient connection test failed: {Error}", e.Message);
        }

        try
        {
            var (success, output) = ExecuteSqlcmd("SELECT 1");
            results["sqlcmd"] = success;
            if (success) _logger.LogInformation("SQLCMD connection test passed");
            else _logger.LogError("SQLCMD connection test failed: {Output}", output);
        }
        catch (Exception e)
        {
            _logger.LogError("SQLCMD connection test failed: {Error}", e.Message);
        }

        return results;
    }

    /// <summary>Read-only bcp connectivity probe: bcp 'SELECT 1' queryout &lt;tmp&gt; ... Never writes real data.</summary>
    public bool TestBcp()
    {
        if (!BcpAvailable()) return false;

        var tempFile = Path.Combine(Path.GetTempPath(), $"rcsbcp_probe_{Guid.NewGuid():N}.dat");
        try
        {
            var cmdArgs = new List<string> { "SELECT 1", "queryout", tempFile, "-c", "-l", "15" };
            if (IsAzure())
            {
                var dsn = _config.GetValueOrDefault("BCP_DSN", "");
                if (string.IsNullOrEmpty(dsn))
                {
                    _logger.LogDebug("bcp connectivity probe skipped: BCP_DSN not set");
                    return false;
                }
                cmdArgs.AddRange(new[] { "-D", "-S", dsn, "-d", _config["DATABASE"], "-U", _config["CLIENT_ID"], "-P", _config["CLIENT_SECRET"] });
            }
            else
            {
                cmdArgs.AddRange(new[] { "-S", _config["SERVER"], "-d", _config["DATABASE"], "-T" });
            }

            var (exitCode, _, _) = RunProcess("bcp", cmdArgs);
            return exitCode == 0;
        }
        catch (Exception e)
        {
            _logger.LogDebug("bcp connectivity probe failed: {Error}", e.Message);
            return false;
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { /* best effort cleanup */ }
        }
    }

    public void CloseConnections()
    {
        if (_connection is null) return;
        try
        {
            _connection.Close();
            _connection.Dispose();
            _logger.LogInformation("Database connection closed");
        }
        catch (Exception e)
        {
            _logger.LogError("Error closing database connection: {Error}", e.Message);
        }
        finally
        {
            _connection = null;
        }
    }

    public bool IsHealthy()
    {
        try
        {
            var conn = GetOpenConnection();
            using var cmd = new SqlCommand("SELECT 1", conn);
            cmd.ExecuteScalar();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        CloseConnections();
        GC.SuppressFinalize(this);
    }
}
