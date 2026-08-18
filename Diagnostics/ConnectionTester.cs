using Microsoft.Extensions.Logging;
using RcsDtMigration.Data;

namespace RcsDtMigration.Diagnostics;

/// <summary>
/// Standalone diagnostic mode (--test-connections): probes every configured
/// environment against SqlClient, sqlcmd and bcp, and reports an OK/FAIL/SKIP
/// matrix. Ported from tools/test_connections.py, simplified to the single
/// deterministic auth method per environment DatabaseHelper already resolves
/// (no multi-candidate probing/caching, unlike the Python original).
/// </summary>
public static class ConnectionTester
{
    private static readonly string[] BannedNameTokens = { "prod", "production", "live" };

    public static int Run(string[] args)
    {
        using var loggerFactory = LoggerFactory.Create(builder =>
            builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        var logger = loggerFactory.CreateLogger("ConnectionTester");

        var configPath = Path.Combine(AppContext.BaseDirectory, "config");
        if (!Directory.Exists(configPath))
        {
            Console.Error.WriteLine($"Config directory not found: {configPath}");
            return 1;
        }

        var envNames = Directory.GetFiles(configPath, "*.env")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var onlyEnvs = ParseEnvFilter(args);
        if (onlyEnvs is not null)
        {
            envNames = envNames.Where(n => onlyEnvs.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        Console.WriteLine();
        Console.WriteLine($"{"Environment",-12} {"Server",-38} {"Azure?",-7} {"SqlClient",-10} {"sqlcmd",-10} {"bcp",-10}");
        Console.WriteLine(new string('-', 90));

        foreach (var envName in envNames)
        {
            if (BannedNameTokens.Any(tok => envName.Contains(tok, StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine($"{envName,-12} {"(skipped: name looks like a production environment)",-38}");
                continue;
            }

            PrintRow(envName, configPath, loggerFactory, logger);
        }

        Console.WriteLine();
        return 0;
    }

    private static void PrintRow(string envName, string configPath, ILoggerFactory loggerFactory, ILogger diagLogger)
    {
        DatabaseHelper? dbHelper = null;
        try
        {
            dbHelper = new DatabaseHelper(envName, loggerFactory.CreateLogger<DatabaseHelper>(), configPath);
            var server = dbHelper.Config.GetValueOrDefault("SERVER", "");
            var database = dbHelper.Config.GetValueOrDefault("DATABASE", "");
            var isAzure = IsAzureLike(server);

            var results = dbHelper.TestConnection();
            var bcpOk = dbHelper.TestBcp();

            Console.WriteLine(
                $"{envName,-12} {Truncate($"{server} ({database})", 38),-38} {(isAzure ? "yes" : "no"),-7} " +
                $"{Status(results.GetValueOrDefault("sqlclient")),-10} {Status(results.GetValueOrDefault("sqlcmd")),-10} {Status(bcpOk),-10}");
        }
        catch (Exception e)
        {
            diagLogger.LogDebug("Probe for {Env} failed during setup: {Error}", envName, e.Message);
            Console.WriteLine($"{envName,-12} {"(config error - see log)",-38} {"",-7} {"FAIL",-10} {"FAIL",-10} {"FAIL",-10}");
        }
        finally
        {
            dbHelper?.Dispose();
        }
    }

    private static string Status(bool ok) => ok ? "OK" : "FAIL";

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";

    // Local, display-only Azure check (DatabaseHelper's own IsAzureSql is private) -
    // same suffix list, used purely for the "Azure?" column, not for auth decisions.
    private static bool IsAzureLike(string server)
    {
        var host = server.Trim().ToLowerInvariant();
        return host.EndsWith(".database.windows.net")
            || host.EndsWith(".database.chinacloudapi.cn")
            || host.EndsWith(".database.usgovcloudapi.net")
            || host.EndsWith(".datawarehouse.fabric.microsoft.com")
            || host.EndsWith(".database.fabric.microsoft.com");
    }

    private static HashSet<string>? ParseEnvFilter(string[] args)
    {
        var idx = Array.IndexOf(args, "--env");
        if (idx < 0 || idx + 1 >= args.Length) return null;
        return args[(idx + 1)..].TakeWhile(a => !a.StartsWith("--"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
