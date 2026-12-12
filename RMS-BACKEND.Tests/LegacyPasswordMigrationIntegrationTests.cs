using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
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
using RMS_BACKEND.Repositories;
using RMS_BACKEND.Security;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Isolated disposable-database integration tests for opportunistic legacy password migration,
/// Identity V2/V3 rehash-on-success, Login/ChangePassword session-issuance race coordination,
/// soft-delete and trailing-space races, and persistence failure rollback.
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

    private static async Task CleanupEmployeeByCodeAsync(
        ApplicationDbContext db,
        LoginAttemptGuard loginGuard,
        string? code)
    {
        if (string.IsNullOrEmpty(code)) return;
        var createdId = await db.Employees.AsNoTracking()
            .Where(e => e.Code == code).Select(e => (int?)e.Id).SingleOrDefaultAsync();
        if (createdId.HasValue)
        {
            await db.AuthSessions.Where(s => s.EmployeeId == createdId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == createdId).ExecuteDeleteAsync();
        }
        await loginGuard.ClearAsync(code);
    }

    private static async Task CleanupSyntheticEmployeeAsync(
        ApplicationDbContext db,
        LoginAttemptGuard loginGuard,
        HttpClient client,
        string? code,
        string hrToken)
    {
        await CleanupEmployeeByCodeAsync(db, loginGuard, code);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hrToken);
        await client.PostAsync("/api/auth/logout", null);
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Legacy_plaintext_login_upgrades_to_identity_v3_hash_and_subsequent_login_reuses_hash()
    {
        var tracker = new SqlCommandTrackingInterceptor();
        using var factory = CreateInstrumentedFactory(tracker);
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

            // Incorrect password fails and never acquires row lock or updates stored plaintext.
            tracker.Reset();
            client.DefaultRequestHeaders.Authorization = null;
            using var wrongLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext + "-wrong" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrongLogin.StatusCode);
            Assert.Equal(0, tracker.EmployeeUpdateCount);
            Assert.Equal(0, tracker.EmployeeLockCount);
            Assert.Equal(legacyPlaintext, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());

            // Valid legacy plaintext login acquires lock, upgrades DB row to Identity v3 hash, and issues a valid session.
            tracker.Reset();
            using var firstLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext });
            Assert.Equal(HttpStatusCode.OK, firstLogin.StatusCode);
            Assert.Equal(1, tracker.EmployeeLockCount);
            Assert.Equal(1, tracker.EmployeeUpdateCount);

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

            // Subsequent login uses the upgraded hash, coordinates session issuance via lock, and executes zero UPDATE [Employees].
            tracker.Reset();
            client.DefaultRequestHeaders.Authorization = null;
            using var secondLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext });
            Assert.Equal(HttpStatusCode.OK, secondLogin.StatusCode);
            Assert.Equal(1, tracker.EmployeeLockCount);
            Assert.Equal(0, tracker.EmployeeUpdateCount);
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
    [Theory]
    [InlineData("IdentityV3_LowIterations")]
    [InlineData("IdentityV3_HmacSha256")]
    [InlineData("IdentityV2")]
    public async Task Historical_identity_hashes_upgrade_on_http_login_and_wrong_password_leaves_them_unchanged(string formatKind)
    {
        var tracker = new SqlCommandTrackingInterceptor();
        using var factory = CreateInstrumentedFactory(tracker);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var password = "rehash9x-" + Guid.NewGuid().ToString("N")[..10];
        var historicalHash = formatKind switch
        {
            "IdentityV3_LowIterations" => new PasswordHasher<Employee>(Options.Create(new PasswordHasherOptions
            {
                CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
                IterationCount = 10_000
            })).HashPassword(new Employee(), password),
            "IdentityV3_HmacSha256" => LegacyPasswordMigrationUnitTests.CreateHistoricalIdentityV3Hash(
                password, KeyDerivationPrf.HMACSHA256, 100_000),
            "IdentityV2" => new PasswordHasher<Employee>(Options.Create(new PasswordHasherOptions
            {
                CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2
            })).HashPassword(new Employee(), password),
            _ => throw new ArgumentOutOfRangeException(nameof(formatKind))
        };

        Assert.Equal(PasswordVerificationStatus.SuccessRehashNeeded,
            PasswordProtector.VerifyDetailed(new Employee { Password = historicalHash }, password));

        var hrToken = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        string? code = null;
        try
        {
            var created = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, historicalHash);
            code = created.Code;
            var employeeId = created.EmployeeId;

            // Incorrect password never rewrites the hash.
            tracker.Reset();
            client.DefaultRequestHeaders.Authorization = null;
            using var badLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = password + "-bad" });
            Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);
            Assert.Equal(0, tracker.EmployeeUpdateCount);
            Assert.Equal(historicalHash, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());

            // Correct password upgrades the historical hash to a current Identity v3 HMAC-SHA512 hash.
            tracker.Reset();
            using var goodLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password });
            Assert.Equal(HttpStatusCode.OK, goodLogin.StatusCode);
            Assert.Equal(1, tracker.EmployeeUpdateCount);

            var upgraded = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == employeeId);
            Assert.NotEqual(historicalHash, upgraded.Password);
            Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, upgraded.Password, StringComparison.Ordinal);
            Assert.InRange(upgraded.Password.Length, 1, PasswordProtector.MaxStoredPasswordLength);
            Assert.Equal(PasswordVerificationStatus.Success, PasswordProtector.VerifyDetailed(upgraded, password));

            using var json = JsonDocument.Parse(await goodLogin.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", json.RootElement.GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);

            // Second login with current hash executes zero UPDATE [Employees] commands.
            tracker.Reset();
            client.DefaultRequestHeaders.Authorization = null;
            using var steadyLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password });
            Assert.Equal(HttpStatusCode.OK, steadyLogin.StatusCode);
            Assert.Equal(0, tracker.EmployeeUpdateCount);
            Assert.Equal(upgraded.Password, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());
        }
        finally
        {
            await CleanupSyntheticEmployeeAsync(db, loginGuard, client, code, hrToken);
        }
    }

    [Trait("Category", "Authentication")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RaceA_Login_acquires_lock_first_and_waiting_ChangePassword_revokes_the_new_session(bool startAsLegacyPlaintext)
    {
        var loginHoldingLockAtSessionInsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changePasswordEnteringLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var loginInterceptor = new SqlCommandTrackingInterceptor(
            onSessionInsert: async () =>
            {
                // Login holds UPDLOCK, HOLDLOCK on Employees[Id] right here while inserting AuthSessions.
                loginHoldingLockAtSessionInsert.TrySetResult();
                await changePasswordEnteringLock.Task.WaitAsync(TimeSpan.FromSeconds(10));
                // Give SQL Server a brief moment to queue ChangePassword on the UPDLOCK before Login commits.
                await Task.Delay(75);
            });

        var changeInterceptor = new SqlCommandTrackingInterceptor(
            onBeforeEmployeeLock: () =>
            {
                changePasswordEnteringLock.TrySetResult();
                return Task.CompletedTask;
            },
            onBeforeAnyEmployeeRead: startAsLegacyPlaintext
                ? () =>
                {
                    // When Login already upgraded a legacy plaintext row inside its transaction, it holds an X lock
                    // on Employees[Id], so ChangePassword blocks on its first SQL read of [Employees] until Login commits.
                    changePasswordEnteringLock.TrySetResult();
                    return Task.CompletedTask;
                }
                : null);

        using var loginFactory = CreateInstrumentedFactory(loginInterceptor);
        using var changeFactory = CreateInstrumentedFactory(changeInterceptor);
        using var setupClient = loginFactory.CreateClient();
        using var scope = loginFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var oldPassword = "RaceAOld9x-" + Guid.NewGuid().ToString("N")[..8];
        var newPassword = "RaceANew9x-" + Guid.NewGuid().ToString("N")[..8];
        var initialStored = startAsLegacyPlaintext
            ? oldPassword
            : PasswordProtector.Hash(new Employee(), oldPassword);

        var hrToken = await sessions.IssueAsync(fixture.HrEmployeeId);
        string? code = null;
        try
        {
            var created = await CreateSyntheticEmployeeWithStoredPasswordAsync(setupClient, db, hrToken, initialStored);
            code = created.Code;
            var employeeId = created.EmployeeId;

            // Pre-existing authenticated session used to call ChangePassword concurrently.
            var existingSessionToken = await sessions.IssueAsync(employeeId);

            loginInterceptor.ArmSessionInsertHook();
            if (startAsLegacyPlaintext)
                changeInterceptor.ArmBeforeAnyEmployeeReadHook();
            else
                changeInterceptor.ArmBeforeEmployeeLockHook();

            using var loginClient = loginFactory.CreateClient();
            var loginTask = loginClient.PostAsJsonAsync("/api/auth/login", new { code, password = oldPassword });

            await loginHoldingLockAtSessionInsert.Task.WaitAsync(TimeSpan.FromSeconds(10));

            using var changeClient = changeFactory.CreateClient();
            changeClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", existingSessionToken);
            var changeTask = changeClient.PostAsJsonAsync("/api/auth/change-password",
                new { currentPassword = oldPassword, newPassword });

            using var loginResponse = await loginTask.WaitAsync(TimeSpan.FromSeconds(15));
            using var changeResponse = await changeTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, changeResponse.StatusCode);

            using var loginJson = JsonDocument.Parse(await loginResponse.Content.ReadAsStringAsync());
            var newlyIssuedToken = loginJson.RootElement.GetProperty("token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(newlyIssuedToken));

            // Critical invariant: after ChangePassword commits, the session Login just created MUST be revoked.
            using var verifyClient = loginFactory.CreateClient();
            verifyClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", newlyIssuedToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await verifyClient.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(0, await db.AuthSessions.AsNoTracking()
                .CountAsync(s => s.EmployeeId == employeeId && s.RevokedUtc == null));

            var finalEmployee = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == employeeId);
            Assert.Equal(PasswordVerificationStatus.Success, PasswordProtector.VerifyDetailed(finalEmployee, newPassword));
            Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(finalEmployee, oldPassword));
        }
        finally
        {
            await CleanupSyntheticEmployeeAsync(db, loginGuard, setupClient, code, hrToken);
        }
    }

    [Trait("Category", "Authentication")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RaceB_ChangePassword_acquires_lock_first_and_waiting_stale_Login_is_rejected_without_session(bool startAsLegacyPlaintext)
    {
        var changeHoldingLockBeforeUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loginEnteringLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var changeInterceptor = new SqlCommandTrackingInterceptor(
            onBeforeEmployeeUpdate: async () =>
            {
                // ChangePassword holds UPDLOCK, HOLDLOCK on Employees[Id] before converting to X via UPDATE.
                // Login's AsNoTracking() pre-check (S lock) succeeds and reads the OLD password, then queues on UPDLOCK.
                changeHoldingLockBeforeUpdate.TrySetResult();
                await loginEnteringLock.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(75);
            });

        var loginInterceptor = new SqlCommandTrackingInterceptor(
            onBeforeEmployeeLock: () =>
            {
                loginEnteringLock.TrySetResult();
                return Task.CompletedTask;
            });

        using var changeFactory = CreateInstrumentedFactory(changeInterceptor);
        using var loginFactory = CreateInstrumentedFactory(loginInterceptor);
        using var setupClient = changeFactory.CreateClient();
        using var scope = changeFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var oldPassword = "RaceBOld9x-" + Guid.NewGuid().ToString("N")[..8];
        var newPassword = "RaceBNew9x-" + Guid.NewGuid().ToString("N")[..8];
        var initialStored = startAsLegacyPlaintext
            ? oldPassword
            : PasswordProtector.Hash(new Employee(), oldPassword);

        var hrToken = await sessions.IssueAsync(fixture.HrEmployeeId);
        string? code = null;
        try
        {
            var created = await CreateSyntheticEmployeeWithStoredPasswordAsync(setupClient, db, hrToken, initialStored);
            code = created.Code;
            var employeeId = created.EmployeeId;

            var existingSessionToken = await sessions.IssueAsync(employeeId);

            changeInterceptor.ArmBeforeEmployeeUpdateHook();
            loginInterceptor.ArmBeforeEmployeeLockHook();

            using var changeClient = changeFactory.CreateClient();
            changeClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", existingSessionToken);
            var changeTask = changeClient.PostAsJsonAsync("/api/auth/change-password",
                new { currentPassword = oldPassword, newPassword });

            await changeHoldingLockBeforeUpdate.Task.WaitAsync(TimeSpan.FromSeconds(10));

            using var loginClient = loginFactory.CreateClient();
            var loginTask = loginClient.PostAsJsonAsync("/api/auth/login", new { code, password = oldPassword });

            using var changeResponse = await changeTask.WaitAsync(TimeSpan.FromSeconds(15));
            using var loginResponse = await loginTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(HttpStatusCode.NoContent, changeResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, loginResponse.StatusCode);

            // Critical invariant: stale Login must create zero sessions; only the pre-existing revoked session exists.
            Assert.Equal(0, await db.AuthSessions.AsNoTracking()
                .CountAsync(s => s.EmployeeId == employeeId && s.RevokedUtc == null));
            Assert.Equal(1, await db.AuthSessions.AsNoTracking()
                .CountAsync(s => s.EmployeeId == employeeId));

            var finalEmployee = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == employeeId);
            Assert.Equal(PasswordVerificationStatus.Success, PasswordProtector.VerifyDetailed(finalEmployee, newPassword));
            Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(finalEmployee, oldPassword));

            // Subsequent login with the new password succeeds.
            using var validLogin = await loginClient.PostAsJsonAsync("/api/auth/login", new { code, password = newPassword });
            Assert.Equal(HttpStatusCode.OK, validLogin.StatusCode);
        }
        finally
        {
            await CleanupSyntheticEmployeeAsync(db, loginGuard, setupClient, code, hrToken);
        }
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Concurrent_legacy_logins_do_not_overwrite_winning_hash_or_leave_plaintext()
    {
        var legacyPlaintext = "race9x-" + Guid.NewGuid().ToString("N")[..10];
        var winningHash = PasswordProtector.Hash(new Employee(), legacyPlaintext);
        var targetEmployeeId = 0;

        // Part A: Deterministic race — another login commits winningHash before this login acquires UPDLOCK, HOLDLOCK.
        var raceInterceptor = new SqlCommandTrackingInterceptor(
            onBeforeEmployeeLock: async () =>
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
            raceInterceptor.ArmBeforeEmployeeLockHook();
            client.DefaultRequestHeaders.Authorization = null;
            using var racedLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code = codeA, password = legacyPlaintext });
            Assert.Equal(HttpStatusCode.OK, racedLogin.StatusCode);
            Assert.Equal(1, raceInterceptor.EmployeeLockCount);
            Assert.Equal(0, raceInterceptor.EmployeeUpdateCount); // Re-verified winning hash without overwriting!

            var storedAfterRace = await db.Employees.AsNoTracking()
                .Where(e => e.Id == targetEmployeeId).Select(e => e.Password).SingleAsync();
            Assert.Equal(winningHash, storedAfterRace);

            using var raceJson = JsonDocument.Parse(await racedLogin.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", raceJson.RootElement.GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);

            // Part B: 4 real simultaneous HTTP logins against a fresh legacy plaintext account.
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

            var tokens = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (_, body) in results)
            {
                using var doc = JsonDocument.Parse(body);
                var token = doc.RootElement.GetProperty("token").GetString()!;
                Assert.True(tokens.Add(token));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
            }
        }
        finally
        {
            await CleanupSyntheticEmployeeAsync(db, loginGuard, client, codeA, hrToken);
            await CleanupEmployeeByCodeAsync(db, loginGuard, codeB);
        }
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Concurrent_admin_reset_case_only_change_trailing_space_and_soft_delete_reject_stale_login()
    {
        var oldPlaintext = "StaleRace9x-" + Guid.NewGuid().ToString("N")[..8];
        var adminResetPassword = "AdminReset9x-" + Guid.NewGuid().ToString("N")[..8];
        var adminResetHash = PasswordProtector.Hash(new Employee(), adminResetPassword);
        var caseOnlyPassword = oldPlaintext.ToLowerInvariant();
        var trailingSpacePassword = oldPlaintext + " ";
        Assert.NotEqual(oldPlaintext, caseOnlyPassword);

        var targetEmployeeId = 0;
        Func<ApplicationDbContext, Task> concurrentMutation = _ => Task.CompletedTask;

        var raceInterceptor = new SqlCommandTrackingInterceptor(
            onBeforeEmployeeLock: async () =>
            {
                if (targetEmployeeId == 0) return;
                await using var concurrentDb = fixture.CreateDbContext();
                AssertSafeTarget(concurrentDb);
                await concurrentMutation(concurrentDb);
            });

        using var factory = CreateInstrumentedFactory(raceInterceptor);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var loginGuard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        AssertSafeTarget(db);

        var hrToken = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        var createdCodes = new List<string>();
        try
        {
            // 1. Concurrent admin password reset to a new hash.
            var emp1 = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, oldPlaintext);
            createdCodes.Add(emp1.Code);
            targetEmployeeId = emp1.EmployeeId;
            concurrentMutation = cdb => cdb.Employees.Where(e => e.Id == emp1.EmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, adminResetHash));

            raceInterceptor.ArmBeforeEmployeeLockHook();
            client.DefaultRequestHeaders.Authorization = null;
            using (var stale1 = await client.PostAsJsonAsync("/api/auth/login", new { code = emp1.Code, password = oldPlaintext }))
                Assert.Equal(HttpStatusCode.Unauthorized, stale1.StatusCode);
            Assert.Equal(adminResetHash, await db.Employees.AsNoTracking().Where(e => e.Id == emp1.EmployeeId).Select(e => e.Password).SingleAsync());
            Assert.Equal(0, await db.AuthSessions.AsNoTracking().CountAsync(s => s.EmployeeId == emp1.EmployeeId));

            // 2. Case-only concurrent password change.
            var emp2 = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, oldPlaintext);
            createdCodes.Add(emp2.Code);
            targetEmployeeId = emp2.EmployeeId;
            concurrentMutation = cdb => cdb.Employees.Where(e => e.Id == emp2.EmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, caseOnlyPassword));

            raceInterceptor.ArmBeforeEmployeeLockHook();
            client.DefaultRequestHeaders.Authorization = null;
            using (var stale2 = await client.PostAsJsonAsync("/api/auth/login", new { code = emp2.Code, password = oldPlaintext }))
                Assert.Equal(HttpStatusCode.Unauthorized, stale2.StatusCode);
            Assert.Equal(caseOnlyPassword, await db.Employees.AsNoTracking().Where(e => e.Id == emp2.EmployeeId).Select(e => e.Password).SingleAsync());
            Assert.Equal(0, await db.AuthSessions.AsNoTracking().CountAsync(s => s.EmployeeId == emp2.EmployeeId));

            // 3. Trailing-space-only concurrent password change (HTTP race + direct SQL DATALENGTH guard verification).
            var emp3 = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, oldPlaintext);
            createdCodes.Add(emp3.Code);
            targetEmployeeId = emp3.EmployeeId;
            concurrentMutation = cdb => cdb.Employees.Where(e => e.Id == emp3.EmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, trailingSpacePassword));

            raceInterceptor.ArmBeforeEmployeeLockHook();
            client.DefaultRequestHeaders.Authorization = null;
            using (var stale3 = await client.PostAsJsonAsync("/api/auth/login", new { code = emp3.Code, password = oldPlaintext }))
                Assert.Equal(HttpStatusCode.Unauthorized, stale3.StatusCode);
            Assert.Equal(trailingSpacePassword, await db.Employees.AsNoTracking().Where(e => e.Id == emp3.EmployeeId).Select(e => e.Password).SingleAsync());
            Assert.Equal(0, await db.AuthSessions.AsNoTracking().CountAsync(s => s.EmployeeId == emp3.EmployeeId));

            // Explicitly prove the SQL DATALENGTH guard rejects SQL Server's ANSI trailing-space '=' equality.
            var conditionalRows = await EmployeeRepository.ExecuteConditionalPasswordUpdateAsync(
                db, emp3.EmployeeId, oldPlaintext, adminResetHash);
            Assert.Equal(0, conditionalRows);
            Assert.Equal(trailingSpacePassword, await db.Employees.AsNoTracking().Where(e => e.Id == emp3.EmployeeId).Select(e => e.Password).SingleAsync());

            // 4. Concurrent employee soft deletion racing with login-time rehash.
            var emp4 = await CreateSyntheticEmployeeWithStoredPasswordAsync(client, db, hrToken, oldPlaintext);
            createdCodes.Add(emp4.Code);
            targetEmployeeId = emp4.EmployeeId;
            concurrentMutation = cdb => cdb.Employees.Where(e => e.Id == emp4.EmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsDeleted, true));

            raceInterceptor.ArmBeforeEmployeeLockHook();
            client.DefaultRequestHeaders.Authorization = null;
            using (var stale4 = await client.PostAsJsonAsync("/api/auth/login", new { code = emp4.Code, password = oldPlaintext }))
                Assert.Equal(HttpStatusCode.Unauthorized, stale4.StatusCode);

            var deletedRow = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == emp4.EmployeeId);
            Assert.True(deletedRow.IsDeleted);
            Assert.Equal(oldPlaintext, deletedRow.Password); // Never mutated after soft deletion.
            Assert.Equal(0, await db.AuthSessions.AsNoTracking().CountAsync(s => s.EmployeeId == emp4.EmployeeId));
        }
        finally
        {
            foreach (var c in createdCodes)
                await CleanupEmployeeByCodeAsync(db, loginGuard, c);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hrToken);
            await client.PostAsync("/api/auth/logout", null);
        }
    }

    [Trait("Category", "Authentication")]
    [Theory]
    [InlineData("RehashUpdateFailure")]
    [InlineData("SessionInsertFailure")]
    public async Task Failed_rehash_or_session_persistence_rolls_back_and_fails_closed_without_secret_leakage(string failurePoint)
    {
        var legacyPlaintext = "PersistFail9x-" + Guid.NewGuid().ToString("N")[..10];
        var failingInterceptor = new SqlCommandTrackingInterceptor(
            onBeforeEmployeeUpdate: failurePoint == "RehashUpdateFailure"
                ? () => throw new InvalidOperationException("Simulated rehash persistence failure.")
                : null,
            onSessionInsert: failurePoint == "SessionInsertFailure"
                ? () => throw new InvalidOperationException("Simulated session persistence failure.")
                : null);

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

            if (failurePoint == "RehashUpdateFailure")
                failingInterceptor.ArmBeforeEmployeeUpdateHook();
            else
                failingInterceptor.ArmSessionInsertHook();

            client.DefaultRequestHeaders.Authorization = null;
            using var failedLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext });

            Assert.Equal(HttpStatusCode.InternalServerError, failedLogin.StatusCode);
            var responseBody = await failedLogin.Content.ReadAsStringAsync();
            Assert.Contains("Login failed", responseBody, StringComparison.Ordinal);
            Assert.DoesNotContain(legacyPlaintext, responseBody, StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordProtector.IdentityV3HashPrefix, responseBody, StringComparison.Ordinal);
            Assert.DoesNotContain("MSSQLLocalDB", responseBody, StringComparison.OrdinalIgnoreCase);

            // Both password rehash and session insert must be rolled back atomically; zero sessions created.
            Assert.Equal(legacyPlaintext, await db.Employees.AsNoTracking()
                .Where(e => e.Id == employeeId).Select(e => e.Password).SingleAsync());
            Assert.Equal(0, await db.AuthSessions.AsNoTracking().CountAsync(s => s.EmployeeId == employeeId));

            // Safe structured warning logged with employee ID and exception type only — zero secrets or connection details.
            var repoWarnings = logCollector.Entries
                .Where(e => e.Category.Contains("EmployeeRepository", StringComparison.Ordinal) && e.Level == LogLevel.Warning)
                .ToList();
            Assert.Single(repoWarnings);
            Assert.Contains(employeeId.ToString(), repoWarnings[0].Message, StringComparison.Ordinal);
            var expectedExceptionType = failurePoint == "SessionInsertFailure"
                ? nameof(DbUpdateException)
                : nameof(InvalidOperationException);
            Assert.Contains(expectedExceptionType, repoWarnings[0].Message, StringComparison.Ordinal);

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
            await CleanupSyntheticEmployeeAsync(db, loginGuard, client, code, hrToken);
        }
    }

    private sealed class SqlCommandTrackingInterceptor(
        Func<Task>? onBeforeEmployeeLock = null,
        Func<Task>? onBeforeEmployeeUpdate = null,
        Func<Task>? onSessionInsert = null,
        Func<Task>? onBeforeAnyEmployeeRead = null) : DbCommandInterceptor
    {
        private int _employeeLockCount;
        private int _employeeUpdateCount;
        private int _armLockHook;
        private int _armUpdateHook;
        private int _armSessionInsertHook;
        private int _armAnyEmployeeReadHook;

        public int EmployeeLockCount => Volatile.Read(ref _employeeLockCount);
        public int EmployeeUpdateCount => Volatile.Read(ref _employeeUpdateCount);

        public void Reset()
        {
            Interlocked.Exchange(ref _employeeLockCount, 0);
            Interlocked.Exchange(ref _employeeUpdateCount, 0);
        }

        public void ArmBeforeEmployeeLockHook() => Interlocked.Exchange(ref _armLockHook, 1);
        public void ArmBeforeEmployeeUpdateHook() => Interlocked.Exchange(ref _armUpdateHook, 1);
        public void ArmSessionInsertHook() => Interlocked.Exchange(ref _armSessionInsertHook, 1);
        public void ArmBeforeAnyEmployeeReadHook() => Interlocked.Exchange(ref _armAnyEmployeeReadHook, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (IsEmployeeLockQuery(command.CommandText))
            {
                Interlocked.Increment(ref _employeeLockCount);
                if (onBeforeEmployeeLock is not null && Interlocked.Exchange(ref _armLockHook, 0) == 1)
                    await onBeforeEmployeeLock();
            }
            else if (IsAuthSessionInsert(command.CommandText))
            {
                if (onSessionInsert is not null && Interlocked.Exchange(ref _armSessionInsertHook, 0) == 1)
                    await onSessionInsert();
            }
            else if (command.CommandText.Contains("[Employees]", StringComparison.OrdinalIgnoreCase))
            {
                if (onBeforeAnyEmployeeRead is not null && Interlocked.Exchange(ref _armAnyEmployeeReadHook, 0) == 1)
                    await onBeforeAnyEmployeeRead();
            }

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (IsEmployeePasswordUpdate(command.CommandText))
            {
                Interlocked.Increment(ref _employeeUpdateCount);
                if (onBeforeEmployeeUpdate is not null && Interlocked.Exchange(ref _armUpdateHook, 0) == 1)
                    await onBeforeEmployeeUpdate();
            }
            else if (IsAuthSessionInsert(command.CommandText))
            {
                if (onSessionInsert is not null && Interlocked.Exchange(ref _armSessionInsertHook, 0) == 1)
                    await onSessionInsert();
            }

            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private static bool IsEmployeeLockQuery(string sql) =>
            sql.Contains("UPDLOCK, HOLDLOCK", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("[Employees]", StringComparison.OrdinalIgnoreCase);

        private static bool IsEmployeePasswordUpdate(string sql) =>
            sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("[Employees]", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("[Password]", StringComparison.OrdinalIgnoreCase);

        private static bool IsAuthSessionInsert(string sql) =>
            sql.Contains("INSERT INTO [AuthSessions]", StringComparison.OrdinalIgnoreCase);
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
