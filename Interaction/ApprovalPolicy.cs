using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Interaction;

/// <summary>
/// Approval gates for the migration, usable interactively or unattended. Ported from interaction.py.
/// Interactive behaviour is unchanged when no flags are passed: the same prompts, the same y/n/q semantics.
/// </summary>
public static class Gates
{
    public const string Staging = "staging";
    public const string Sql = "sql";
}

public enum ApproveMode { None, Staging, All }

/// <summary>Decides whether an approval gate proceeds.</summary>
public class ApprovalPolicy
{
    public bool NonInteractive { get; }
    public ApproveMode AutoApprove { get; }
    private readonly ILogger _logger;

    public ApprovalPolicy(bool nonInteractive = false, ApproveMode autoApprove = ApproveMode.None, ILogger? logger = null)
    {
        NonInteractive = nonInteractive;
        AutoApprove = autoApprove;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    public bool IsAutoApproved(string gate)
    {
        if (AutoApprove == ApproveMode.All) return true;
        if (AutoApprove == ApproveMode.Staging) return gate == Gates.Staging;
        return false;
    }

    public bool ApprovesEverything => AutoApprove == ApproveMode.All;

    public string Describe() => $"{(NonInteractive ? "non-interactive" : "interactive")}, auto-approve={AutoApprove.ToString().ToLowerInvariant()}";

    /// <summary>Return true to proceed. Throws OperationCanceledException if the user quits ('q').</summary>
    public bool Confirm(string prompt, string gate)
    {
        if (IsAutoApproved(gate))
        {
            _logger.LogInformation("[auto-approved: {Gate}] {Prompt}", gate, prompt);
            return true;
        }

        if (NonInteractive)
        {
            // Never prompt. Not approved means declined, said plainly so an unattended run
            // that does nothing is not mistaken for success.
            _logger.LogWarning(
                "[declined: {Gate}] {Prompt} — running non-interactively and this gate is not covered by --auto-approve={AutoApprove}",
                gate, prompt, AutoApprove.ToString().ToLowerInvariant());
            return false;
        }

        string? answer;
        try
        {
            Console.Write($"{prompt} (y/n/q): ");
            answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        }
        catch (IOException)
        {
            answer = null;
        }

        if (answer is null)
        {
            // No console, or stdin closed: a bare ReadLine() here used to return null with
            // nothing to show for it, equivalent to Python's EOFError mid-run.
            _logger.LogError(
                "[declined: {Gate}] {Prompt} — no console available to read a response. Pass --non-interactive with --auto-approve to run unattended.",
                gate, prompt);
            return false;
        }

        if (answer == "q") throw new OperationCanceledException("User requested quit");
        return answer == "y";
    }
}

public static class InteractionHelpers
{
    /// <summary>True if there is a console to prompt on.</summary>
    public static bool StdinIsInteractive()
    {
        try { return !Console.IsInputRedirected; }
        catch { return false; }
    }

    /// <summary>
    /// Build a policy, and reject combinations that cannot do useful work.
    /// Two footguns are refused up front rather than discovered per customer:
    ///   - non-interactive with nothing auto-approved would decline every gate and migrate
    ///     nothing, while still exiting successfully.
    ///   - no console and no flags would fail on the first prompt.
    /// </summary>
    public static ApprovalPolicy ResolvePolicy(bool nonInteractive, ApproveMode autoApprove, ILogger logger)
    {
        if (nonInteractive && autoApprove == ApproveMode.None)
        {
            throw new InvalidOperationException(
                "Refusing to run: --non-interactive with --auto-approve=none would decline every " +
                "approval gate and migrate nothing. Pass --auto-approve=staging or --auto-approve=all.");
        }

        if (!nonInteractive && !StdinIsInteractive())
        {
            if (autoApprove == ApproveMode.All)
            {
                logger.LogWarning("No console detected; proceeding because --auto-approve=all covers every gate.");
                nonInteractive = true;
            }
            else
            {
                throw new InvalidOperationException(
                    "Refusing to run: no console is available to answer the approval prompts, and " +
                    $"--auto-approve={autoApprove.ToString().ToLowerInvariant()} does not cover every gate. " +
                    "Pass --non-interactive --auto-approve=all to run unattended.");
            }
        }

        var policy = new ApprovalPolicy(nonInteractive, autoApprove, logger);
        logger.LogInformation("Approval policy: {Description}", policy.Describe());
        return policy;
    }
}
