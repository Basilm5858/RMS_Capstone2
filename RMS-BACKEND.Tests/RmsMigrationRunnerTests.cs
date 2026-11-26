using RMS_BACKEND.Data;
using Xunit;

namespace RMS_BACKEND.Tests;

public class RmsMigrationRunnerTests
{
    [Theory]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=RMS;Trusted_Connection=True", true)]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=Other;Trusted_Connection=True", true)]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=RMS;User Id=sa;Password=no", true)]
    [InlineData(@"Server=localhost;Database=RMS;Trusted_Connection=True", true)]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=RMS;Trusted_Connection=True", false)]
    public void Migration_target_guard_rejects_unsafe_targets(string connectionString, bool isDevelopment)
    {
        if (connectionString.Contains("Database=RMS", StringComparison.Ordinal)
            && connectionString.Contains("Trusted_Connection=True", StringComparison.Ordinal)
            && !connectionString.Contains("User Id", StringComparison.Ordinal)
            && connectionString.StartsWith(@"Server=(localdb)\MSSQLLocalDB", StringComparison.Ordinal)
            && isDevelopment)
            RmsMigrationRunner.ValidateLocalDevelopmentTarget(connectionString, isDevelopment);
        else
            Assert.Throws<InvalidOperationException>(() => RmsMigrationRunner.ValidateLocalDevelopmentTarget(connectionString, isDevelopment));
    }

    [Fact]
    public void Disposable_database_requires_explicit_opt_in_and_name_prefix()
    {
        const string disposable = @"Server=(localdb)\MSSQLLocalDB;Database=RMS_EF_Test_Validation;Trusted_Connection=True";
        Assert.Throws<InvalidOperationException>(() => RmsMigrationRunner.ValidateLocalDevelopmentTarget(disposable, true));
        RmsMigrationRunner.ValidateLocalDevelopmentTarget(disposable, true, allowDisposableDatabase: true);
    }
}
