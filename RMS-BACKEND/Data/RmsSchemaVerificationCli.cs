using Microsoft.Extensions.DependencyInjection;

namespace RMS_BACKEND.Data;

/// <summary>
/// Isolated, strictly read-only CLI entry point for <see cref="RmsSchemaVerifier.VerifyConvergedAsync"/>.
/// Never invokes <see cref="RmsMigrationRunner"/>, <c>Database.Migrate()</c>, <c>EnsureCreated()</c>,
/// <c>EnsureDeleted()</c>, seeding, or any database write operation.
/// </summary>
public static class RmsSchemaVerificationCli
{
    public const string VerifyConvergedSchemaFlag = "--verify-converged-schema";

    private static readonly string[] ContradictoryFlags =
    [
        "--apply-migrations",
        "--adopt-existing-baseline",
        "--allow-disposable-database",
        "--provision-initial-hr",
        "--seed-demo-data"
    ];

    public static bool ShouldHandle(string[] args) =>
        args.Any(a => string.Equals(a, VerifyConvergedSchemaFlag, StringComparison.Ordinal));

    public static string? ValidateArguments(string[] args)
    {
        if (!ShouldHandle(args))
            return $"Expected '{VerifyConvergedSchemaFlag}'.";

        var conflicts = args
            .Where(a => ContradictoryFlags.Contains(a, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (conflicts.Length > 0)
            return $"Contradictory CLI arguments: '{VerifyConvergedSchemaFlag}' is mutually exclusive with {string.Join(", ", conflicts.Select(c => $"'{c}'"))}.";

        var unexpected = args
            .Where(a => !string.Equals(a, VerifyConvergedSchemaFlag, StringComparison.Ordinal))
            .ToArray();
        if (unexpected.Length > 0)
            return $"Unsupported extra CLI argument(s) with '{VerifyConvergedSchemaFlag}': {string.Join(", ", unexpected.Select(u => $"'{u}'"))}.";

        return null;
    }

    public static async Task<int> RunAsync(
        string[] args,
        IServiceProvider services,
        TextWriter? stdout = null,
        TextWriter? stderr = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        var argError = ValidateArguments(args);
        if (argError is not null)
        {
            await stderr.WriteLineAsync($"VERIFY_CONVERGED_SCHEMA FAILED: {argError}");
            return 2;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await RunWithContextAsync(db, stdout, stderr);
    }

    public static async Task<int> RunWithContextAsync(
        ApplicationDbContext db,
        TextWriter? stdout = null,
        TextWriter? stderr = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        IReadOnlyList<string> errors;
        try
        {
            errors = await RmsSchemaVerifier.VerifyConvergedAsync(db);
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"VERIFY_CONVERGED_SCHEMA ERROR: Database connection or read-only verification failed: {ex.Message}");
            return 1;
        }

        if (errors.Count == 0)
        {
            await stdout.WriteLineAsync("VERIFY_CONVERGED_SCHEMA PASS: Converged RMS schema verified (0 structural errors).");
            return 0;
        }

        await stderr.WriteLineAsync($"VERIFY_CONVERGED_SCHEMA FAIL: {errors.Count} structural verification error(s) detected:");
        foreach (var error in errors)
            await stderr.WriteLineAsync($" - {error}");
        return 1;
    }
}
