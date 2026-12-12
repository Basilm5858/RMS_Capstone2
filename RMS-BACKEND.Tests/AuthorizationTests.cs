using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RMS_BACKEND.Data;
using RMS_BACKEND.Security;
using Xunit;

namespace RMS_BACKEND.Tests;

[Collection(IsolatedRmsDatabaseCollection.Name)]
public class AuthorizationTests(IsolatedRmsDatabaseFixture fixture)
{
    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Login_accepts_the_stored_test_password_and_rejects_the_old_bypass()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var employee = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == fixture.HrEmployeeId);
        var originalPassword = employee.Password;
        try
        {
            using var rejected = await client.PostAsJsonAsync("/api/auth/login",
                new { code = employee.Code, password = "Pass@1234" });
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);

            using var accepted = await client.PostAsJsonAsync("/api/auth/login",
                new { code = employee.Code, password = originalPassword });
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            using var json = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", json.RootElement.GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.NoContent,
                (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        }
        finally
        {
            // Restore seeded baseline password after opportunistic rehash so shared fixture state stays deterministic.
            await db.Employees.Where(e => e.Id == fixture.HrEmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, originalPassword));
        }
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task New_employee_and_password_change_store_hashes_and_revoke_the_old_session()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var code = "RMS_HASH_" + Guid.NewGuid().ToString("N")[..12];
        var initialPassword = "initial9x";
        var changedPassword = "changed9x";
        var hrToken = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hrToken);
            using var created = await client.PostAsJsonAsync("/api/employees", new
            {
                code, name = "Temporary password workflow test", password = initialPassword,
                dateOfEmployment = new DateTime(2020, 1, 1), employeeRole = 0,
                employeeLevelId = 1, departmentID = 7
            });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var employee = await db.Employees.AsNoTracking().SingleAsync(e => e.Code == code);
            Assert.NotEqual(initialPassword, employee.Password);
            Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, employee.Password, StringComparison.Ordinal);
            Assert.True(PasswordProtector.Verify(employee, initialPassword));

            client.DefaultRequestHeaders.Authorization = null;
            using var signedIn = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = initialPassword });
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
            using var loginJson = JsonDocument.Parse(await signedIn.Content.ReadAsStringAsync());
            var oldToken = loginJson.RootElement.GetProperty("token").GetString();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldToken);
            using var changed = await client.PostAsJsonAsync("/api/auth/change-password",
                new { currentPassword = initialPassword, newPassword = changedPassword });
            Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
            var updatedEmployee = await db.Employees.AsNoTracking().SingleAsync(e => e.Code == code);
            Assert.NotEqual(changedPassword, updatedEmployee.Password);
            Assert.NotEqual(employee.Password, updatedEmployee.Password);
            Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, updatedEmployee.Password, StringComparison.Ordinal);
            Assert.True(PasswordProtector.Verify(updatedEmployee, changedPassword));
            Assert.False(PasswordProtector.Verify(updatedEmployee, initialPassword));
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);

            client.DefaultRequestHeaders.Authorization = null;
            using var oldLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = initialPassword });
            Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
            using var newLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = changedPassword });
            Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);
            using var newJson = JsonDocument.Parse(await newLogin.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", newJson.RootElement.GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.NoContent,
                (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        }
        finally
        {
            var createdId = await db.Employees.AsNoTracking().Where(e => e.Code == code)
                .Select(e => (int?)e.Id).SingleOrDefaultAsync();
            if (createdId.HasValue)
            {
                await db.AuthSessions.Where(s => s.EmployeeId == createdId).ExecuteDeleteAsync();
                await db.Employees.Where(e => e.Id == createdId).ExecuteDeleteAsync();
            }
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hrToken);
            await client.PostAsync("/api/auth/logout", null);
        }
    }

    [Trait("Category", "Authentication")]
    [Fact]
    public async Task Legacy_plaintext_account_can_change_password_over_http_and_migrates_to_hash()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        var targetDatabase = db.Database.GetDbConnection().Database;
        Assert.Equal(fixture.DatabaseName, targetDatabase);
        Assert.StartsWith("RMS_EF_Test_", targetDatabase, StringComparison.Ordinal);
        Assert.NotEqual("RMS", targetDatabase, StringComparer.OrdinalIgnoreCase);

        var code = "RMS_LEGACY_" + Guid.NewGuid().ToString("N")[..12];
        var creationPassword = "creation9x-" + Guid.NewGuid().ToString("N")[..8];
        var legacyPlaintext = "legacy9x-" + Guid.NewGuid().ToString("N")[..8];
        var newPassword = "migrated9x-" + Guid.NewGuid().ToString("N")[..8];
        var hrToken = await sessions.IssueAsync(fixture.HrEmployeeId);
        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hrToken);
            using var created = await client.PostAsJsonAsync("/api/employees", new
            {
                code, name = "Legacy plaintext migration test", password = creationPassword,
                dateOfEmployment = new DateTime(2020, 1, 1), employeeRole = 0,
                employeeLevelId = 1, departmentID = 7
            });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var createdEmployee = await db.Employees.AsNoTracking().SingleAsync(e => e.Code == code);

            // Simulate an account created before password hashing was introduced.
            Assert.Equal(1, await db.Employees.Where(e => e.Id == createdEmployee.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, legacyPlaintext)));

            // Issue the test session directly via SessionService without calling POST /api/auth/login
            // so login-time rehash does not migrate the row before POST /api/auth/change-password executes.
            var existingSessionToken = await sessions.IssueAsync(createdEmployee.Id);
            Assert.False(string.IsNullOrWhiteSpace(existingSessionToken));

            // Confirm the database still stores the exact legacy plaintext immediately before ChangePassword.
            var beforeChange = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == createdEmployee.Id);
            Assert.Equal(legacyPlaintext, beforeChange.Password);
            Assert.False(beforeChange.Password.StartsWith(PasswordProtector.IdentityV3HashPrefix, StringComparison.Ordinal));

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", existingSessionToken);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);

            using var changed = await client.PostAsJsonAsync("/api/auth/change-password",
                new { currentPassword = legacyPlaintext, newPassword });
            Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);

            var migrated = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == createdEmployee.Id);
            Assert.NotEqual(legacyPlaintext, migrated.Password);
            Assert.NotEqual(newPassword, migrated.Password);
            Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, migrated.Password, StringComparison.Ordinal);
            Assert.InRange(migrated.Password.Length, 1, PasswordProtector.MaxStoredPasswordLength);
            Assert.False(PasswordProtector.Verify(migrated, legacyPlaintext));
            Assert.True(PasswordProtector.Verify(migrated, newPassword));
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);

            client.DefaultRequestHeaders.Authorization = null;
            using var oldLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = legacyPlaintext });
            Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
            using var newLogin = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = newPassword });
            Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);
            using var newJson = JsonDocument.Parse(await newLogin.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", newJson.RootElement.GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.NoContent,
                (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        }
        finally
        {
            var createdId = await db.Employees.AsNoTracking().Where(e => e.Code == code)
                .Select(e => (int?)e.Id).SingleOrDefaultAsync();
            if (createdId.HasValue)
            {
                await db.AuthSessions.Where(s => s.EmployeeId == createdId).ExecuteDeleteAsync();
                await db.Employees.Where(e => e.Id == createdId).ExecuteDeleteAsync();
            }
            await scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>().ClearAsync(code);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hrToken);
            await client.PostAsync("/api/auth/logout", null);
        }
    }

    [Trait("Category", "Dashboard")]
    [Fact]
    public async Task Pending_stats_include_requests_awaiting_HR()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "DASH_" + Guid.NewGuid().ToString("N")[..8], "Dashboard Pending HR Employee",
            7, 2, RMS_BACKEND.Models.EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        var txId = await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
            db, empId, 2, new DateTime(2030, 1, 15), new DateTime(2030, 1, 15), 2, "RMS_PENDING_HR_TEST");
        try
        {
            var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.PostAsJsonAsync("/api/dashboard/stats", new { employeeId = empId });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(1, json.RootElement.GetProperty("pendingRequests").GetInt32());
        }
        finally
        {
            await db.Transactions.Where(t => t.Id == txId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
        }
    }

    [Trait("Category", "EmployeeHierarchy")]
    [Fact]
    public async Task Manager_cycle_is_a_validation_error_not_a_server_error()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Build an isolated hierarchy: rootMgr -> childMgr -> trying to set rootMgr.ManagerId = childMgr must fail with 400.
        var rootMgrId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "CYC_R_" + Guid.NewGuid().ToString("N")[..8], "Cycle Root Manager",
            7, 2, RMS_BACKEND.Models.EmployeeRole.Manager, null, new DateTime(2020, 1, 1));
        var childMgrId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "CYC_C_" + Guid.NewGuid().ToString("N")[..8], "Cycle Child Manager",
            7, 2, RMS_BACKEND.Models.EmployeeRole.Employee, rootMgrId, new DateTime(2020, 1, 1));
        try
        {
            var current = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == rootMgrId);
            var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.PutAsJsonAsync($"/api/employees/{rootMgrId}", new
            {
                current.Code, current.Name, current.DateOfEmployment,
                employeeRole = (short)current.EmployeeRole,
                current.EmployeeLevelId, current.DepartmentID, managerId = childMgrId
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null((await db.Employees.AsNoTracking().SingleAsync(e => e.Id == rootMgrId)).ManagerId);
        }
        finally
        {
            await db.Employees.Where(e => e.Id == childMgrId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.ManagerId, (int?)null));
            await db.Employees.Where(e => e.Id == childMgrId || e.Id == rootMgrId).ExecuteDeleteAsync();
        }
    }

    [Trait("Category", "Authorization")]
    [Theory]
    [InlineData("/api/employees")]
    [InlineData("/api/transactions/all")]
    [InlineData("/api/leavebalance/all")]
    public async Task Anonymous_or_forged_headers_are_not_accepted(string path)
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Employee-Id", fixture.HrEmployeeId.ToString());
        client.DefaultRequestHeaders.Add("X-Employee-Role", "HR");

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task Employee_session_cannot_become_HR_by_forging_headers()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        var token = await sessions.IssueAsync(fixture.PrimaryEmployeeId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Employee-Id", fixture.HrEmployeeId.ToString());
        client.DefaultRequestHeaders.Add("X-Employee-Role", "HR");

        using var response = await client.GetAsync("/api/employees");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var logout = await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
    }

    [Trait("Category", "Authorization")]
    [Theory]
    [InlineData("GET", "/api/employees/1")]
    [InlineData("GET", "/api/employees/substitutes")]
    [InlineData("POST", "/api/employees")]
    [InlineData("PUT", "/api/employees/1")]
    [InlineData("DELETE", "/api/employees/1")]
    [InlineData("POST", "/api/employees/recalculate-managers")]
    [InlineData("GET", "/api/transactions/1")]
    [InlineData("GET", "/api/transactions/my-requests")]
    [InlineData("GET", "/api/transactions/my-team-requests")]
    [InlineData("POST", "/api/transactions")]
    [InlineData("PUT", "/api/transactions/1")]
    [InlineData("POST", "/api/transactions/1/cancel")]
    [InlineData("POST", "/api/transactions/1/approve")]
    [InlineData("POST", "/api/transactions/1/reject")]
    [InlineData("POST", "/api/transactions/filter")]
    [InlineData("GET", "/api/leavebalance/2")]
    [InlineData("GET", "/api/leavebalance/my-balance")]
    [InlineData("GET", "/api/leavebalance/team-balances")]
    [InlineData("GET", "/api/leavebalance/department/7")]
    [InlineData("POST", "/api/dashboard/stats")]
    [InlineData("POST", "/api/dashboard/charts")]
    [InlineData("GET", "/api/auth/me")]
    [InlineData("POST", "/api/auth/logout")]
    [InlineData("POST", "/api/auth/change-password")]
    public async Task Every_nonlogin_route_rejects_anonymous_requests(string method, string path)
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("X-Employee-Id", fixture.HrEmployeeId.ToString());
        request.Headers.Add("X-Employee-Role", "HR");
        if (method is "POST" or "PUT") request.Content = JsonContent.Create(new { });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task Employee_session_is_scoped_and_logout_revokes_it()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.PrimaryEmployeeId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Employee-Id", fixture.HrEmployeeId.ToString());
        client.DefaultRequestHeaders.Add("X-Employee-Role", "HR");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/transactions/{fixture.PrimaryEmployeePendingTxId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/transactions/{fixture.OtherTeamEmployeePendingTxId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/transactions/all")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/leavebalance/{fixture.OtherTeamEmployeeId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task Cross_team_manager_cannot_approve_or_reject()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.OtherManagerEmployeeId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var originalStatus = await db.Transactions.AsNoTracking().Where(t => t.Id == fixture.PrimaryEmployeePendingTxId)
            .Select(t => t.StatusID).SingleAsync();
        using var approve = await client.PostAsJsonAsync($"/api/transactions/{fixture.PrimaryEmployeePendingTxId}/approve", new { responseMessage = "test" });
        using var reject = await client.PostAsJsonAsync($"/api/transactions/{fixture.PrimaryEmployeePendingTxId}/reject", new { responseMessage = "test" });
        Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, reject.StatusCode);
        Assert.Equal(originalStatus, await db.Transactions.AsNoTracking().Where(t => t.Id == fixture.PrimaryEmployeePendingTxId).Select(t => t.StatusID).SingleAsync());
        await client.PostAsync("/api/auth/logout", null);
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task Expired_session_is_rejected()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.PrimaryEmployeeId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var bytes = Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "=");
        var hash = SHA256.HashData(bytes);
        var session = await db.AuthSessions.SingleAsync(s => s.TokenHash == hash);
        session.CreatedUtc = DateTime.UtcNow.AddHours(-2);
        session.ExpiresUtc = DateTime.UtcNow.AddHours(-1);
        await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task Employee_filters_and_dashboard_never_escape_own_scope()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.PrimaryEmployeeId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Employee-Role", "HR");

        using var filtered = await client.PostAsJsonAsync("/api/transactions/filter", new { });
        Assert.Equal(HttpStatusCode.OK, filtered.StatusCode);
        using var filteredJson = JsonDocument.Parse(await filtered.Content.ReadAsStringAsync());
        Assert.All(filteredJson.RootElement.GetProperty("items").EnumerateArray(), item =>
            Assert.Equal(fixture.PrimaryEmployeeId, item.GetProperty("employeeId").GetInt32()));

        using var stats = await client.PostAsJsonAsync("/api/dashboard/stats", new { });
        Assert.Equal(HttpStatusCode.OK, stats.StatusCode);
        using var statsJson = JsonDocument.Parse(await stats.Content.ReadAsStringAsync());
        Assert.True(statsJson.RootElement.GetProperty("totalRequests").GetInt32() >= 1);

        using var substitutes = await client.GetAsync("/api/employees/substitutes");
        Assert.Equal(HttpStatusCode.OK, substitutes.StatusCode);
        using var substituteJson = JsonDocument.Parse(await substitutes.Content.ReadAsStringAsync());
        Assert.All(substituteJson.RootElement.EnumerateArray(), item =>
            Assert.Equal(7, item.GetProperty("departmentID").GetInt32()));
        await client.PostAsync("/api/auth/logout", null);
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task HR_session_can_access_organization_data_even_with_employee_headers()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Employee-Id", fixture.PrimaryEmployeeId.ToString());
        client.DefaultRequestHeaders.Add("X-Employee-Role", "Employee");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/employees")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/transactions/all")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/leavebalance/all")).StatusCode);
        await client.PostAsync("/api/auth/logout", null);
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task Password_change_rejects_wrong_current_secret_without_changing_account()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var before = await db.Employees.AsNoTracking().Where(e => e.Id == fixture.PrimaryEmployeeId).Select(e => e.Password).SingleAsync();
        var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.PrimaryEmployeeId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.PostAsJsonAsync("/api/auth/change-password",
            new { currentPassword = "intentionally-wrong-password", newPassword = "another-strong-test-password" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await db.Employees.AsNoTracking().Where(e => e.Id == fixture.PrimaryEmployeeId).Select(e => e.Password).SingleAsync());
        await client.PostAsync("/api/auth/logout", null);
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task Login_rate_limit_rejects_repeated_attempts()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var guard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        var code = "RMS_LIMIT_TEST_" + Guid.NewGuid().ToString("N");
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                using var response = await client.PostAsJsonAsync("/api/auth/login",
                    new { code, password = "wrong" });
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
            using var limited = await client.PostAsJsonAsync("/api/auth/login",
                new { code, password = "wrong" });
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        }
        finally { await guard.ClearAsync(code); }
    }

    [Trait("Category", "EmployeeLifecycle")]
    [Fact]
    public async Task Invalid_employee_role_is_rejected_before_any_insert()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var code = "RMS_AUTOTEST_ROLE_" + Guid.NewGuid().ToString("N");
        var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(fixture.HrEmployeeId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await client.PostAsJsonAsync("/api/employees", new
            {
                code, name = "Synthetic invalid role", password = "synthetic-test-password",
                dateOfEmployment = "2020-01-01", employeeRole = 9,
                employeeLevelId = 1, departmentID = 7
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(await db.Employees.AsNoTracking().AnyAsync(e => e.Code == code));
        }
        finally { await client.PostAsync("/api/auth/logout", null); }
    }

    [Trait("Category", "Authorization")]
    [Fact]
    public async Task Untrusted_browser_origin_is_not_allowed_by_CORS()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/employees");
        request.Headers.Add("Origin", "https://untrusted.example");
        request.Headers.Add("Access-Control-Request-Method", "GET");
        using var response = await client.SendAsync(request);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }
}
