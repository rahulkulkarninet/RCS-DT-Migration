using System.Text;
using Microsoft.Extensions.Logging;
using RcsDtMigration.Diagnostics;
using RcsDtMigration.Interaction;
using RcsDtMigration.Logging;
using RcsDtMigration.Orchestration;

namespace RcsDtMigration;

/// <summary>Run the RCS to DT migration. Ported from Run_Migration.py.</summary>
class Program
{
    // testse is deliberately not offered in the interactive menu (matches
    // Python's KNOWN_ENVIRONMENTS) - it's reachable only via an explicit CLI arg.
    private static readonly string[] KnownEnvironments = { "dev", "uat", "v10", "scratch" };

    static int Main(string[] args)
    {
        // Needed for StagingProcessor's Windows-1252 fallback (legacy CSV exports).
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (args.Contains("--test-connections"))
        {
            return ConnectionTester.Run(args);
        }

        string? environment;
        bool nonInteractive;
        ApproveMode autoApprove;
        int? resumeLoadId;
        try
        {
            (environment, nonInteractive, autoApprove, resumeLoadId) = ParseArgs(args);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }

        environment = ResolveEnvironment(environment);

        var logFile = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "migration_process.log");

        using var loggerFactory = LoggerFactory.Create(builder =>
            builder.AddProvider(new ProcessFileLoggerProvider(logFile)).SetMinimumLevel(LogLevel.Information));

        var logger = loggerFactory.CreateLogger("RcsDtMigration");
        logger.LogInformation("Log file location: {LogFile}", logFile);
        logger.LogInformation("Starting migration for environment: {Environment}", environment);

        CustomerProcessor? processor = null;
        try
        {
            var approvalPolicy = InteractionHelpers.ResolvePolicy(nonInteractive, autoApprove, logger);

            if (resumeLoadId.HasValue)
            {
                logger.LogInformation(
                    "RESUME: adopting LoadID {LoadId}; SQL files already recorded complete for it will be skipped", resumeLoadId);
            }

            processor = new CustomerProcessor(environment, loggerFactory, approvalPolicy, resumeLoadId);

            if (!processor.Initialize())
            {
                logger.LogError("Failed to initialize Customer Processor");
                return 1;
            }

            logger.LogInformation("Customer Processor initialized successfully");
            var customerResults = processor.ProcessStagingToMigration();

            var hasFailures = customerResults.Values.Any(r =>
                r.OverallStatus == "FAILED" || !r.ProcessingSuccess || r.SetupFailed);

            if (hasFailures)
            {
                logger.LogError("Migration completed with failures");
                return 1;
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Process interrupted by user");
            return 0;
        }
        catch (Exception e)
        {
            logger.LogError("Process failed with error: {Error}", e.Message);
            logger.LogError("Traceback: {Trace}", e.ToString());
            return 1;
        }
        finally
        {
            processor?.Cleanup();
            logger.LogInformation("Process completed");
        }
    }

    private static (string? environment, bool nonInteractive, ApproveMode autoApprove, int? resumeLoadId) ParseArgs(string[] args)
    {
        string? environment = null;
        var nonInteractive = false;
        var autoApprove = ApproveMode.None;
        int? resumeLoadId = null;
        var sawPositional = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--non-interactive":
                    nonInteractive = true;
                    break;
                case "--auto-approve":
                    if (i + 1 >= args.Length) throw new ArgumentException("--auto-approve requires a value: none, staging, or all.");
                    autoApprove = args[++i].ToLowerInvariant() switch
                    {
                        "none" => ApproveMode.None,
                        "staging" => ApproveMode.Staging,
                        "all" => ApproveMode.All,
                        var v => throw new ArgumentException($"Invalid --auto-approve value '{v}'. Must be one of: none, staging, all."),
                    };
                    break;
                case "--resume-load-id":
                    if (i + 1 >= args.Length) throw new ArgumentException("--resume-load-id requires a numeric value.");
                    if (!int.TryParse(args[++i], out var parsed)) throw new ArgumentException("--resume-load-id must be a number.");
                    resumeLoadId = parsed;
                    break;
                default:
                    if (args[i].StartsWith("--")) throw new ArgumentException($"Unknown option: {args[i]}");
                    if (sawPositional) throw new ArgumentException($"Unexpected extra argument: {args[i]}");
                    environment = args[i];
                    sawPositional = true;
                    break;
            }
        }

        return (environment, nonInteractive, autoApprove, resumeLoadId);
    }

    /// <summary>Resolve target environment from CLI argument or interactive prompt. Ported from Run_Migration.py's resolve_environment.</summary>
    private static string ResolveEnvironment(string? selected)
    {
        if (!string.IsNullOrWhiteSpace(selected)) return selected.Trim();
        if (!InteractionHelpers.StdinIsInteractive()) return "dev";

        var allowed = string.Join('/', KnownEnvironments);
        while (true)
        {
            Console.Write($"Select environment [{allowed}] (default: dev): ");
            var choice = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(choice)) return "dev";
            if (KnownEnvironments.Contains(choice)) return choice;
            Console.WriteLine($"Invalid environment '{choice}'. Choose one of: {allowed}");
        }
    }
}
