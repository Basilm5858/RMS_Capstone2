using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RMS_BACKEND.Data;
using RMS_BACKEND.Models;
using RMS_BACKEND.Security;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Isolated disposable-database integration tests for opportunistic legacy password migration,
/// Identity rehash-on-success, concurrency safety, and persistence failure handling.
/// Runs exclusively against <see cref="IsolatedRmsDatabaseFixture"/> (<c>RMS_EF_Test_*</c>).
/// </summary>
[Collection(IsolatedRmsDatabaseCollection.Name)]
public sealed class LegacyPasswordMigrationIntegrationTests(IsolatedRmsDatabaseFixture fixture)
{
    private void AssertSafeTarget(ApplicationDbContext db)
    {
        var dbName = db.Database.GetDbConnection().Database;
        Assert.Equal(fixture.DatabaseName, dbName);
        Assert.StartsWith("RMS_EF_Test_", dbName, StringComparison.Ordinal);
        Assert.NotEqual("RMS", dbName, StringComparer.OrdinalIgnoreCase);
    }

    private WebApplicationFactory<Program> CreateInstrumentedFactory(
        IInterceptor? interceptor = null,
        ILoggerProvider? loggerProvider = null)
    {
        IsolatedRmsDatabaseFixture.AssertSafeDisposableDatabaseName(fixture.DatabaseName);
        return fixture.CreateFactory().WithWebHostBuilder(builder =>
        {
            if (loggerProvider is not null)
                builder.ConfigureLogging(logging => logging.AddProvider(loggerProvider));

            if (interceptor is not null)
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
                    services.AddDbContext<ApplicationDbContext>(options =>
                        options.UseSqlServer(fixture.ConnectionString).AddInterceptors(interceptor));
                });
            }
        });
    }

    private async Task<(int EmployeeId, string Code)> CreateSyntheticEmployeeWithStoredPasswordAsync(
        HttpClient client,
        ApplicationDbContext db,
        string hrToken,
        string storedPassword)
    {
        var code = "RMS_MIG_" + Guid.NewGuid().ToString("N")[..12];
        var initialCreationPassword = "init9x-" + Guid.NewGuid().ToString("N")[..10];
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hrToken);
        using var created = await client.PostAsJsonAsync("/api/employees", new
        {
            code,
            name = "Legacy migration integration test",
            password = initialCreationPassword,
            dateOfEmployment = new DateTime(2020, 1, 1),
            employeeRole = 0,
            employeeLevelId = 1,
            departmentID = 7
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var employeeId = await db.Employees.AsNoTracking()
            .Where(e => e.Code == code).Select(e => e.Id).SingleAsync();

        Assert.Equal(1, await db.Employees.Where(e => e.Id == employeeId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, storedPassword)));
        return (employeeId, code);
    }

    private static async Task CleanupSyntheticEmployeeAsync(
        ApplicationDbContext db,
        LoginAttemptGuard loginGuard,
        HttpClient client,
        string? code,
        string hrToken)
    {
        if (!string.IsNullOrEmpty(code))
        {
            var createdId = await db.Employees.AsNoTracking()
                .Where(e => e.Code == code).Select(e => (int?)e.Id).SingleOrDefaultAsync();
            if (createdId.HasValue)
            {
                await db.AuthSessions.Where(s => s.EmployeeId == createdId).ExecuteDeleteAsync();
                await db.Employees.Where(e => e.Id == createdId).ExecuteDeleteAsync();
            }
            await loginGuard.ClearAsync(code);
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hrToken);
        await client.PostAsync("/api/auth/logout", null);
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Legacy_plaintext_login_upgrades_to_identity_v3_hash_and_subsequent_login_reuses_hash()
    {
        var updateCounter = new EmployeeUpdateTrackingInterceptor();
        using var factory = CreateInstrumentedFactory(updateCounter);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var legacyPlaintext = "legacy9x-" + Guid.NewGuid().ToString("N")[..10];
        var hrToken = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        string? code = null;
        try
        {
            var created = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, legacyPlaintext);
            code = created.Code;
            var employeeId = created.EmployeeId;

            // Incorrect password must fail and never modify stored plaintext.
            updateCounter.Reset();
            client.DefaultRequestHeaders.Authorization = null;
            using var wrongLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext + "-wrong" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrongLogin.StatusCode);
            Assert.Equal(0, updateCounter.EmployeeUpdateCount);
            Assert.Equal(legacyPlaintext, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());

            // Valid legacy plaintext login succeeds, upgrades DB row to Identity v3 hash, and issues a valid session.
            updateCounter.Reset();
            using var firstLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext });
            Assert.Equal(HttpStatusCode.OK, firstLogin.StatusCode);
            Assert.Equal(1, updateCounter.EmployeeUpdateCount);

            using var firstJson = JsonDocument.Parse(await firstLogin.Content.ReadAsStringAsync());
            var firstToken = firstJson.RootElement.GetProperty("token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(firstToken));
            Assert.Equal(code, firstJson.RootElement.GetProperty("code").GetString());

            var upgradedEmployee = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == employeeId);
            Assert.NotEqual(legacyPlaintext, upgradedEmployee.Password);
            Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, upgradedEmployee.Password, StringComparison.Ordinal);
            Assert.InRange(upgradedEmployee.Password.Length, 1, PasswordProtector.MaxStoredPasswordLength);
            Assert.Equal(PasswordVerificationStatus.Success,
                PasswordProtector.VerifyDetailed(upgradedEmployee, legacyPlaintext));

            // Session authorization and logout remain intact.
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", firstToken);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/employees")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);

            // Subsequent login uses the upgraded hash and does not rewrite it unnecessarily.
            updateCounter.Reset();
            client.DefaultRequestHeaders.Authorization = null;
            using var secondLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext });
            Assert.Equal(HttpStatusCode.OK, secondLogin.StatusCode);
            Assert.Equal(0, updateCounter.EmployeeUpdateCount);
            Assert.Equal(upgradedEmployee.Password, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());

            using var secondJson = JsonDocument.Parse(await secondLogin.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", secondJson.RootElement.GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        }
        finally
        {
            await CleanupSyntheticEmployeeAsync(db, loginGuard, client, code, hrToken);
        }
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Outdated_identity_hash_upgrades_on_success_and_wrong_password_leaves_it_unchanged()
    {
        var updateCounter = new EmployeeUpdateTrackingInterceptor();
        using var factory = CreateInstrumentedFactory(updateCounter);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var password = "rehash9x-" + Guid.NewGuid().ToString("N")[..10];
        var lowIterHasher = new PasswordHasher<Employee>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
            IterationCount = 10_000
        }));
        var lowIterHash = lowIterHasher.HashPassword(new Employee(), password);
        Assert.Equal(PasswordVerificationStatus.SuccessRehashNeeded,
            PasswordProtector.VerifyDetailed(new Employee { Password = lowIterHash }, password));

        var hrToken = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        string? code = null;
        try
        {
            var created = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, lowIterHash);
            code = created.Code;
            var employeeId = created.EmployeeId;

            // Incorrect password never rewrites the hash.
            updateCounter.Reset();
            client.DefaultRequestHeaders.Authorization = null;
            using var badLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = password + "-bad" });
            Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);
            Assert.Equal(0, updateCounter.EmployeeUpdateCount);
            Assert.Equal(lowIterHash, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());

            // Correct password upgrades the low-iteration hash to a current Identity v3 hash.
            updateCounter.Reset();
            using var goodLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password });
            Assert.Equal(HttpStatusCode.OK, goodLogin.StatusCode);
            Assert.Equal(1, updateCounter.EmployeeUpdateCount);

            var upgraded = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == employeeId);
            Assert.NotEqual(lowIterHash, upgraded.Password);
            Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, upgraded.Password, StringComparison.Ordinal);
            Assert.Equal(PasswordVerificationStatus.Success, PasswordProtector.VerifyDetailed(upgraded, password));

            using var json = JsonDocument.Parse(await goodLogin.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", json.RootElement.GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);

            // Second login with current hash executes zero UPDATE [Employees] commands.
            updateCounter.Reset();
            client.DefaultRequestHeaders.Authorization = null;
            using var steadyLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password });
            Assert.Equal(HttpStatusCode.OK, steadyLogin.StatusCode);
            Assert.Equal(0, updateCounter.EmployeeUpdateCount);
            Assert.Equal(upgraded.Password, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());
        }
        finally
        {
            await CleanupSyntheticEmployeeAsync(db, loginGuard, client, code, hrToken);
        }
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Concurrent_legacy_logins_do_not_overwrite_winning_hash_or_leave_plaintext()
    {
        var legacyPlaintext = "race9x-" + Guid.NewGuid().ToString("N")[..10];
        var winningHash = PasswordProtector.Hash(new Employee(), legacyPlaintext);
        var targetEmployeeId = 0;

        // Part A: Deterministic race — another login commits winningHash right before this request's conditional UPDATE.
        var raceInterceptor = new EmployeeUpdateTrackingInterceptor(async () =>
        {
            if (targetEmployeeId == 0) return;
            await using var concurrentDb = fixture.CreateDbContext();
            AssertSafeTarget(concurrentDb);
            await concurrentDb.Employees.Where(e => e.Id == targetEmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, winningHash));
        });

        using var factory = CreateInstrumentedFactory(raceInterceptor);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var hrToken = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        string? codeA = null;
        string? codeB = null;
        try
        {
            var createdA = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, legacyPlaintext);
            codeA = createdA.Code;
            targetEmployeeId = createdA.EmployeeId;

            raceInterceptor.Reset();
            raceInterceptor.EnableBeforeNextUpdateHook();
            client.DefaultRequestHeaders.Authorization = null;
            using var racedLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code = codeA, password = legacyPlaintext });
            Assert.Equal(HttpStatusCode.OK, racedLogin.StatusCode);
            Assert.Equal(1, raceInterceptor.EmployeeUpdateCount);

            // Winning hash must not be overwritten; reloaded verification succeeds and session works.
            var storedAfterRace = await db.Employees.AsNoTracking()
                .Where(e => e.Id == targetEmployeeId).Select(e => e.Password).SingleAsync();
            Assert.Equal(winningHash, storedAfterRace);

            using var raceJson = JsonDocument.Parse(await racedLogin.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", raceJson.RootElement.GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);

            // Part B: Real simultaneous HTTP logins against a fresh legacy plaintext account.
            targetEmployeeId = 0;
            var createdB = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, legacyPlaintext);
            codeB = createdB.Code;
            var parallelEmployeeId = createdB.EmployeeId;

            using var plainFactory = fixture.CreateFactory();
            var loginTasks = Enumerable.Range(0, 4).Select(async _ =>
            {
                using var parallelClient = plainFactory.CreateClient();
                using var resp = await parallelClient.PostAsJsonAsync("/api/auth/login",
                    new { code = codeB, password = legacyPlaintext });
                var body = await resp.Content.ReadAsStringAsync();
                return (resp.StatusCode, body);
            });
            var results = await Task.WhenAll(loginTasks);

            Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            var storedParallel = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == parallelEmployeeId);
            Assert.NotEqual(legacyPlaintext, storedParallel.Password);
            Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, storedParallel.Password, StringComparison.Ordinal);
            Assert.Equal(PasswordVerificationStatus.Success,
                PasswordProtector.VerifyDetailed(storedParallel, legacyPlaintext));

            foreach (var (_, body) in results)
            {
                using var doc = JsonDocument.Parse(body);
                var token = doc.RootElement.GetProperty("token").GetString();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
            }
        }
        finally
        {
            await CleanupSyntheticEmployeeAsync(db, loginGuard, client, codeA, hrToken);
            if (codeB is not null)
            {
                var idB = await db.Employees.AsNoTracking().Where(e => e.Code == codeB).Select(e => (int?)e.Id).SingleOrDefaultAsync();
                if (idB.HasValue)
                {
                    await db.AuthSessions.Where(s => s.EmployeeId == idB).ExecuteDeleteAsync();
                    await db.Employees.Where(e => e.Id == idB).ExecuteDeleteAsync();
                }
                await loginGuard.ClearAsync(codeB);
            }
        }
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Concurrent_password_change_is_not_overwritten_and_rejects_stale_login_without_session()
    {
        var oldPlaintext = "StaleRace9x-" + Guid.NewGuid().ToString("N")[..8];
        var concurrentNewPassword = "AdminReset9x-" + Guid.NewGuid().ToString("N")[..8];
        var concurrentNewHash = PasswordProtector.Hash(new Employee(), concurrentNewPassword);
        var caseOnlyChangedPassword = oldPlaintext.ToLowerInvariant();
        Assert.NotEqual(oldPlaintext, caseOnlyChangedPassword);

        var targetEmployeeId = 0;
        var concurrentReplacementValue = concurrentNewHash;

        var raceInterceptor = new EmployeeUpdateTrackingInterceptor(async () =>
        {
            if (targetEmployeeId == 0) return;
            await using var concurrentDb = fixture.CreateDbContext();
            AssertSafeTarget(concurrentDb);
            await concurrentDb.Employees.Where(e => e.Id == targetEmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, concurrentReplacementValue));
        });

        using var factory = CreateInstrumentedFactory(raceInterceptor);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var hrToken = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        string? codeA = null;
        string? codeB = null;
        try
        {
            // Scenario A: Concurrent password change to a new hashed password during legacy login rehash.
            var createdA = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, oldPlaintext);
            codeA = createdA.Code;
            targetEmployeeId = createdA.EmployeeId;
            concurrentReplacementValue = concurrentNewHash;

            raceInterceptor.EnableBeforeNextUpdateHook();
            client.DefaultRequestHeaders.Authorization = null;
            using var staleLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code = codeA, password = oldPlaintext });
            Assert.Equal(HttpStatusCode.Unauthorized, staleLogin.StatusCode);

            // Concurrent password must remain intact and zero sessions may be issued for the stale attempt.
            Assert.Equal(concurrentNewHash, await db.Employees.AsNoTracking()
                .Where(e => e.Id == targetEmployeeId).Select(e => e.Password).SingleAsync());
            Assert.Equal(0, await db.AuthSessions.AsNoTracking().CountAsync(s => s.EmployeeId == targetEmployeeId));

            // New password still authenticates cleanly.
            using var validLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code = codeA, password = concurrentNewPassword });
            Assert.Equal(HttpStatusCode.OK, validLogin.StatusCode);

            // Scenario B: Case-only concurrent password change must also be detected by binary collation guard.
            var createdB = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, oldPlaintext);
            codeB = createdB.Code;
            targetEmployeeId = createdB.EmployeeId;
            concurrentReplacementValue = caseOnlyChangedPassword;

            raceInterceptor.EnableBeforeNextUpdateHook();
            client.DefaultRequestHeaders.Authorization = null;
            using var caseStaleLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code = codeB, password = oldPlaintext });
            Assert.Equal(HttpStatusCode.Unauthorized, caseStaleLogin.StatusCode);
            Assert.Equal(caseOnlyChangedPassword, await db.Employees.AsNoTracking()
                .Where(e => e.Id == targetEmployeeId).Select(e => e.Password).SingleAsync());
            Assert.Equal(0, await db.AuthSessions.AsNoTracking().CountAsync(s => s.EmployeeId == targetEmployeeId));
        }
        finally
        {
            await CleanupSyntheticEmployeeAsync(db, loginGuard, client, codeA, hrToken);
            if (codeB is not null)
            {
                var idB = await db.Employees.AsNoTracking().Where(e => e.Code == codeB).Select(e => (int?)e.Id).SingleOrDefaultAsync();
                if (idB.HasValue)
                {
                    await db.AuthSessions.Where(s => s.EmployeeId == idB).ExecuteDeleteAsync();
                    await db.Employees.Where(e => e.Id == idB).ExecuteDeleteAsync();
                }
                await loginGuard.ClearAsync(codeB);
            }
        }
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Failed_rehash_persistence_fails_closed_without_session_or_secret_leakage()
    {
        var legacyPlaintext = "PersistFail9x-" + Guid.NewGuid().ToString("N")[..10];
        var failingInterceptor = new EmployeeUpdateTrackingInterceptor();
        using var logCollector = new InMemoryLogCollector();
        using var factory = CreateInstrumentedFactory(failingInterceptor, logCollector);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var hrToken = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        string? code = null;
        try
        {
            var created = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, legacyPlaintext);
            code = created.Code;
            var employeeId = created.EmployeeId;

            failingInterceptor.EnableFailureOnUpdate();
            client.DefaultRequestHeaders.Authorization = null;
            using var failedLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext });

            Assert.Equal(HttpStatusCode.InternalServerError, failedLogin.StatusCode);
            var responseBody = await failedLogin.Content.ReadAsStringAsync();
            Assert.Contains("Login failed", responseBody, StringComparison.Ordinal);
            Assert.DoesNotContain(legacyPlaintext, responseBody, StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordProtector.IdentityV3HashPrefix, responseBody, StringComparison.Ordinal);
            Assert.DoesNotContain("MSSQLLocalDB", responseBody, StringComparison.OrdinalIgnoreCase);

            // Stored password remains unmodified and no session is created.
            Assert.Equal(legacyPlaintext, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());
            Assert.Equal(0, await db.AuthSessions.AsNoTracking().CountAsync(s => s.EmployeeId == employeeId));

            // Safe structured warning logged with employee ID and exception type only — zero secrets or connection details.
            var repoWarnings = logCollector.Entries
                .Where(e => e.Category.Contains("EmployeeRepository", StringComparison.Ordinal) && e.Level == LogLevel.Warning)
                .ToList();
            Assert.Single(repoWarnings);
            Assert.Contains(employeeId.ToString(), repoWarnings[0].Message, StringComparison.Ordinal);
            Assert.Contains(nameof(InvalidOperationException), repoWarnings[0].Message, StringComparison.Ordinal);

            Assert.All(logCollector.Entries, entry =>
            {
                Assert.DoesNotContain(legacyPlaintext, entry.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(PasswordProtector.IdentityV3HashPrefix, entry.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("MSSQLLocalDB", entry.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(fixture.DatabaseName, entry.Message, StringComparison.OrdinalIgnoreCase);
            });
        }
        finally
        {
            failingInterceptor.DisableFailureOnUpdate();
            await CleanupSyntheticEmployeeAsync(db, loginGuard, client, code, hrToken);
        }
    }

    private sealed class EmployeeUpdateTrackingInterceptor(Func<Task>? beforeUpdate = null) : DbCommandInterceptor
    {
        private int _employeeUpdateCount;
        private int _armHook;
        private int _failUpdate;

        public int EmployeeUpdateCount => Volatile.Read(ref _employeeUpdateCount);

        public void Reset() => Interlocked.Exchange(ref _employeeUpdateCount, 0);

        public void EnableBeforeNextUpdateHook() => Interlocked.Exchange(ref _armHook, 1);

        public void EnableFailureOnUpdate() => Interlocked.Exchange(ref _failUpdate, 1);

        public void DisableFailureOnUpdate() => Interlocked.Exchange(ref _failUpdate, 0);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (IsEmployeePasswordUpdate(command.CommandText))
            {
                Interlocked.Increment(ref _employeeUpdateCount);
                if (Volatile.Read(ref _failUpdate) == 1)
                    throw new InvalidOperationException("Simulated rehash persistence failure.");
                if (beforeUpdate is not null && Interlocked.Exchange(ref _armHook, 0) == 1)
                    await beforeUpdate();
            }

            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private static bool IsEmployeePasswordUpdate(string sql) =>
            sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("[Employees]", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("[Password]", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class InMemoryLogCollector : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CollectorLogger(categoryName, Entries);

        public void Dispose() { }

        private sealed class CollectorLogger(
            string category,
            ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, logLevel, formatter(state, exception)));
        }
    }
}
