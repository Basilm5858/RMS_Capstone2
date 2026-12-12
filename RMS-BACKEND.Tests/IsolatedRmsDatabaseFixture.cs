using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RMS_BACKEND.Data;
using RMS_BACKEND.Models;
using RMS_BACKEND.Services;
using Xunit;

namespace RMS_BACKEND.Tests;

[CollectionDefinition(IsolatedRmsDatabaseCollection.Name)]
public sealed class IsolatedRmsDatabaseCollection : ICollectionFixture<IsolatedRmsDatabaseFixture>
{
    public const string Name = "IsolatedRmsDatabase";
}

/// <summary>
/// Provisions a uniquely named disposable LocalDB database per test run using the EF migration chain.
/// Never connects to, mutates, or drops the primary RMS database.
/// </summary>
public sealed class IsolatedRmsDatabaseFixture : IAsyncLifetime
{
    public const string SharedSeedPassword = "TestSeedPassword9";
    private const string Prefix = "RMS_EF_Test_";
    private const string MasterConnectionString =
        @"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;Encrypt=False;Pooling=False;";

    private bool _createdByThisRun;

    public string DatabaseName { get; }
    public string ConnectionString { get; }

    public int HrEmployeeId { get; private set; }
    public int BoardEmployeeId { get; private set; }
    public int ManagerEmployeeId { get; private set; }
    public int OtherManagerEmployeeId { get; private set; }
    public int PrimaryEmployeeId { get; private set; }
    public int ColleagueEmployeeId { get; private set; }
    public int OtherTeamEmployeeId { get; private set; }

    public int PrimaryEmployeePendingTxId { get; private set; }
    public int OtherTeamEmployeePendingTxId { get; private set; }
    public int ColleagueApprovedTxId { get; private set; }

    public IsolatedRmsDatabaseFixture()
    {
        DatabaseName = $"{Prefix}Suite_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        AssertSafeDisposableDatabaseName(DatabaseName);
        ConnectionString = BuildLocalDbConnectionString(DatabaseName);
    }

    public static string BuildLocalDbConnectionString(string databaseName)
    {
        AssertSafeDisposableDatabaseName(databaseName);
        return $@"Server=(localdb)\MSSQLLocalDB;Database={databaseName};Trusted_Connection=True;Encrypt=False;";
    }

    public static void AssertSafeDisposableDatabaseName(string databaseName)
    {
        if (string.IsNullOrWhiteSpace(databaseName)
            || string.Equals(databaseName, "RMS", StringComparison.OrdinalIgnoreCase)
            || !databaseName.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Refusing unsafe test database name '{databaseName}'.");
    }

    public async Task InitializeAsync()
    {
        AssertSafeDisposableDatabaseName(DatabaseName);
        await CreateEmptyDatabaseAsync(DatabaseName);
        _createdByThisRun = true;

        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
        await SeedDeterministicBaselineAsync(db);
    }

    private static async Task CreateEmptyDatabaseAsync(string databaseName)
    {
        AssertSafeDisposableDatabaseName(databaseName);
        await using var connection = new SqlConnection(MasterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{databaseName}];";
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (!_createdByThisRun) return;
        await DropOwnedDatabaseAsync(DatabaseName);
        _createdByThisRun = false;
    }

    public ApplicationDbContext CreateDbContext(params IInterceptor[] interceptors)
    {
        AssertSafeDisposableDatabaseName(DatabaseName);
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(ConnectionString);
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return new ApplicationDbContext(builder.Options);
    }

    public WebApplicationFactory<Program> CreateFactory(string environment = "Testing")
    {
        AssertSafeDisposableDatabaseName(DatabaseName);
        return new IsolatedRmsWebApplicationFactory(ConnectionString, environment);
    }

    public static async Task<DisposableIsolatedDatabase> CreateFreshEmptyMigratedDatabaseAsync(string tag)
    {
        var dbName = $"{Prefix}{tag}_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        AssertSafeDisposableDatabaseName(dbName);
        await CreateEmptyDatabaseAsync(dbName);
        var connectionString = BuildLocalDbConnectionString(dbName);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(connectionString).Options;
        await using (var db = new ApplicationDbContext(options))
            await db.Database.MigrateAsync();
        return new DisposableIsolatedDatabase(dbName, connectionString);
    }

    internal static async Task DropOwnedDatabaseAsync(string databaseName)
    {
        AssertSafeDisposableDatabaseName(databaseName);
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(MasterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            IF DB_ID(N'{databaseName}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{databaseName}];
            END
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task SeedDeterministicBaselineAsync(ApplicationDbContext db)
    {
        var hireDate = new DateTime(2020, 1, 1);

        HrEmployeeId = await InsertEmployeeAsync(db, "TEST-HR-01", "Test HR Admin", 10, 2, EmployeeRole.Manager, null, hireDate);
        BoardEmployeeId = await InsertEmployeeAsync(db, "TEST-BOARD-01", "Test Board Member", 11, 2, EmployeeRole.Manager, null, hireDate);
        ManagerEmployeeId = await InsertEmployeeAsync(db, "TEST-MGR-01", "Test Quality Manager", 7, 2, EmployeeRole.Manager, HrEmployeeId, hireDate);
        OtherManagerEmployeeId = await InsertEmployeeAsync(db, "TEST-MGR-02", "Test Production Manager", 8, 2, EmployeeRole.Manager, null, hireDate);
        PrimaryEmployeeId = await InsertEmployeeAsync(db, "TEST-EMP-01", "Test Primary Employee", 7, 2, EmployeeRole.Employee, ManagerEmployeeId, hireDate);
        ColleagueEmployeeId = await InsertEmployeeAsync(db, "TEST-EMP-02", "Test Quality Colleague", 7, 1, EmployeeRole.Employee, ManagerEmployeeId, hireDate);
        OtherTeamEmployeeId = await InsertEmployeeAsync(db, "TEST-EMP-03", "Test Production Employee", 8, 1, EmployeeRole.Employee, OtherManagerEmployeeId, hireDate);

        PrimaryEmployeePendingTxId = await InsertTransactionAsync(
            db, PrimaryEmployeeId, 2, new DateTime(2026, 3, 2), new DateTime(2026, 3, 4),
            TransactionStatus.Pending, "SEED_PRIMARY_PENDING");
        OtherTeamEmployeePendingTxId = await InsertTransactionAsync(
            db, OtherTeamEmployeeId, 2, new DateTime(2026, 3, 10), new DateTime(2026, 3, 10),
            TransactionStatus.Pending, "SEED_OTHER_TEAM_PENDING");
        ColleagueApprovedTxId = await InsertTransactionAsync(
            db, ColleagueEmployeeId, 2, new DateTime(2026, 4, 1), new DateTime(2026, 4, 2),
            TransactionStatus.ApprovedByHR, "SEED_COLLEAGUE_APPROVED");
    }

    public static async Task<int> InsertEmployeeAsync(
        ApplicationDbContext db,
        string code,
        string name,
        int departmentId,
        int employeeLevelId,
        EmployeeRole role,
        int? managerId,
        DateTime dateOfEmployment,
        bool isDeleted = false,
        string password = SharedSeedPassword)
    {
        var id = await SequenceIdAllocator.NextEmployeeIdAsync(db);
        db.Employees.Add(new Employee
        {
            Id = id,
            Code = code,
            Name = name,
            Password = password,
            DepartmentID = departmentId,
            EmployeeLevelId = employeeLevelId,
            EmployeeRole = role,
            ManagerId = managerId,
            DateOfEmployment = dateOfEmployment,
            IsDeleted = isDeleted
        });
        await db.SaveChangesAsync();
        return id;
    }

    public static async Task<int> InsertTransactionAsync(
        ApplicationDbContext db,
        int employeeId,
        int transactionTypeId,
        DateTime startDate,
        DateTime endDate,
        int statusId,
        string rationale)
    {
        var id = await SequenceIdAllocator.NextTransactionIdAsync(db);
        db.Transactions.Add(new Transaction
        {
            Id = id,
            EmployeeId = employeeId,
            TransactionTypesID = transactionTypeId,
            StartDate = startDate,
            EndDate = endDate,
            StatusID = statusId,
            CreationDate = DateTime.UtcNow,
            LeaveRationale = rationale,
            ResponseMessage = string.Empty
        });
        await db.SaveChangesAsync();
        return id;
    }

    private sealed class IsolatedRmsWebApplicationFactory(string connectionString, string environment)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString
                }));
        }
    }
}

public sealed class DisposableIsolatedDatabase : IAsyncDisposable
{
    private bool _disposed;

    public string DatabaseName { get; }
    public string ConnectionString { get; }

    internal DisposableIsolatedDatabase(string databaseName, string connectionString)
    {
        IsolatedRmsDatabaseFixture.AssertSafeDisposableDatabaseName(databaseName);
        DatabaseName = databaseName;
        ConnectionString = connectionString;
    }

    public ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(ConnectionString).Options);

    public WebApplicationFactory<Program> CreateFactory(string environment = "Development") =>
        new LocalFactory(ConnectionString, environment);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(DatabaseName);
    }

    private sealed class LocalFactory(string connectionString, string environment) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString
                }));
        }
    }
}
