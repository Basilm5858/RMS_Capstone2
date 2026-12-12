using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RMS_BACKEND.Data;
using RMS_BACKEND.DTOs;
using RMS_BACKEND.Models;
using RMS_BACKEND.Security;
using RMS_BACKEND.Services;
using Xunit;

namespace RMS_BACKEND.Tests;

[Collection(IsolatedRmsDatabaseCollection.Name)]
public class SixBugsRemediationIntegrationTests(IsolatedRmsDatabaseFixture fixture)
{
    private static async Task<HttpClient> CreateAuthorizedClientAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, int employeeId)
    {
        using var scope = factory.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<SessionService>().IssueAsync(employeeId);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static MultipartFormDataContent BuildSickLeaveMultipart(string startDate, string endDate, string rationale)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent("1"), "TransactionTypesID");
        form.Add(new StringContent(startDate), "StartDate");
        form.Add(new StringContent(endDate), "EndDate");
        form.Add(new StringContent(rationale), "LeaveRationale");
        var file = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4\nsick-leave-test"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "MedicalDocuments", "doctor-note.pdf");
        return form;
    }

    // -------------------------------------------------------------------------
    // BUG 1 — HR Self-Approval & Self-Rejection (API Integration)
    // -------------------------------------------------------------------------

    [Trait("Category", "Bug1_SelfApproval")]
    [Fact]
    public async Task HR_cannot_self_approve_or_self_reject_via_API_but_can_approve_other_employees()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var hrClient = await CreateAuthorizedClientAsync(factory, fixture.HrEmployeeId);
        var empClient = await CreateAuthorizedClientAsync(factory, fixture.PrimaryEmployeeId);

        int? hrRequestId = null;
        int? empRequestId = null;
        try
        {
            // HR creates their own Annual Leave request
            using var hrCreate = await hrClient.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-11-02", endDate = "2026-11-02",
                leaveRationale = "BUG1_HR_SELF_" + Guid.NewGuid().ToString("N")[..8]
            });
            Assert.Equal(HttpStatusCode.OK, hrCreate.StatusCode);
            var hrTx = await hrCreate.Content.ReadFromJsonAsync<TransactionResponseDto>();
            Assert.NotNull(hrTx);
            hrRequestId = hrTx!.Id;

            // HR attempts to self-approve -> 403 Forbidden
            using var selfApprove = await hrClient.PostAsJsonAsync(
                $"/api/transactions/{hrRequestId}/approve", new { responseMessage = "self approve" });
            Assert.Equal(HttpStatusCode.Forbidden, selfApprove.StatusCode);

            // HR attempts to self-reject -> 403 Forbidden
            using var selfReject = await hrClient.PostAsJsonAsync(
                $"/api/transactions/{hrRequestId}/reject", new { responseMessage = "self reject" });
            Assert.Equal(HttpStatusCode.Forbidden, selfReject.StatusCode);

            // Verify HR request stayed Pending with 0 audit records
            var persistedHr = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == hrRequestId);
            Assert.Equal(TransactionStatus.Pending, persistedHr.StatusID);
            Assert.Equal(0, await db.RequestDecisionAudit.CountAsync(a => a.TransactionId == hrRequestId));

            // Another employee creates a request; HR approving another employee succeeds
            using var empCreate = await empClient.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-11-04", endDate = "2026-11-04",
                leaveRationale = "BUG1_EMP_REQ_" + Guid.NewGuid().ToString("N")[..8]
            });
            Assert.Equal(HttpStatusCode.OK, empCreate.StatusCode);
            var empTx = await empCreate.Content.ReadFromJsonAsync<TransactionResponseDto>();
            Assert.NotNull(empTx);
            empRequestId = empTx!.Id;

            using var hrApproveOther = await hrClient.PostAsJsonAsync(
                $"/api/transactions/{empRequestId}/approve", new { responseMessage = "Approved by HR" });
            Assert.Equal(HttpStatusCode.OK, hrApproveOther.StatusCode);
            var approvedOther = await hrApproveOther.Content.ReadFromJsonAsync<TransactionResponseDto>();
            Assert.Equal(TransactionStatus.ApprovedByHR, approvedOther!.StatusID);
            Assert.Equal(1, await db.RequestDecisionAudit.CountAsync(a => a.TransactionId == empRequestId && a.ActorEmployeeId == fixture.HrEmployeeId));
        }
        finally
        {
            var ids = new[] { hrRequestId, empRequestId }.Where(x => x.HasValue).Select(x => x!.Value).ToArray();
            if (ids.Length > 0)
            {
                await db.RequestDecisionAudit.Where(a => ids.Contains(a.TransactionId)).ExecuteDeleteAsync();
                await db.Transactions.Where(t => ids.Contains(t.Id)).ExecuteDeleteAsync();
            }
            hrClient.Dispose();
            empClient.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // BUG 2 — Unpaid Leave, Bonus Leave Restriction & DemoDataSeeder Execution
    // -------------------------------------------------------------------------

    [Trait("Category", "Bug2_UnpaidAndBonus")]
    [Fact]
    public async Task Unpaid_leave_succeeds_at_zero_balance_and_during_probation_without_deducting_paid_balance()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        // 1. Employee with ZERO remaining paid balance (Level A = 15/yr, 15 approved days already used in 2026)
        var zeroBalEmpId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG2_ZERO_" + Guid.NewGuid().ToString("N")[..8], "Zero Balance Employee",
            7, 1, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        var exhaustedTxId = await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
            db, zeroBalEmpId, 2, new DateTime(2026, 6, 1), new DateTime(2026, 6, 15),
            TransactionStatus.ApprovedByHR, "BUG2_EXHAUST_15_DAYS");

        // 2. Employee currently inside 6-month probation (hired 2 months before request)
        var probationEmpId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG2_PROB_" + Guid.NewGuid().ToString("N")[..8], "Probation Employee",
            7, 2, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2026, 8, 1));

        var zeroClient = await CreateAuthorizedClientAsync(factory, zeroBalEmpId);
        var probClient = await CreateAuthorizedClientAsync(factory, probationEmpId);
        var hrClient = await CreateAuthorizedClientAsync(factory, fixture.HrEmployeeId);
        try
        {
            var beforeZero = await zeroClient.GetFromJsonAsync<LeaveBalanceDto>("/api/leavebalance/my-balance?asOfDate=2026-12-31");
            Assert.NotNull(beforeZero);
            Assert.Equal(0.0, beforeZero!.LeaveBalance, precision: 5);

            // Submit 3-day Unpaid Leave with 0 paid balance -> 200 OK
            using var unpaidZeroResp = await zeroClient.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 5, startDate = "2026-12-10", endDate = "2026-12-12",
                leaveRationale = "BUG2_UNPAID_ZERO"
            });
            Assert.Equal(HttpStatusCode.OK, unpaidZeroResp.StatusCode);
            var unpaidZero = await unpaidZeroResp.Content.ReadFromJsonAsync<TransactionResponseDto>();
            Assert.Equal(3.0, unpaidZero!.CalculatedDays, precision: 5);

            // Approve Unpaid Leave and verify paid balance remains unchanged (still 0.0)
            using var approveZero = await hrClient.PostAsJsonAsync(
                $"/api/transactions/{unpaidZero.Id}/approve", new { responseMessage = "Approved unpaid" });
            Assert.Equal(HttpStatusCode.OK, approveZero.StatusCode);
            var afterZero = await zeroClient.GetFromJsonAsync<LeaveBalanceDto>("/api/leavebalance/my-balance?asOfDate=2026-12-31");
            Assert.Equal(beforeZero.LeaveBalance, afterZero!.LeaveBalance, precision: 5);
            Assert.Equal(beforeZero.LeaveUsed, afterZero.LeaveUsed, precision: 5);

            // Submit 2-day Unpaid Leave during probation -> 200 OK
            var beforeProb = await probClient.GetFromJsonAsync<LeaveBalanceDto>("/api/leavebalance/my-balance?asOfDate=2026-10-15");
            Assert.True(beforeProb!.IsInProbation);
            Assert.Equal(0.0, beforeProb.LeaveBalance, precision: 5);

            using var unpaidProbResp = await probClient.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 5, startDate = "2026-10-12", endDate = "2026-10-13",
                leaveRationale = "BUG2_UNPAID_PROBATION"
            });
            Assert.Equal(HttpStatusCode.OK, unpaidProbResp.StatusCode);
            var unpaidProb = await unpaidProbResp.Content.ReadFromJsonAsync<TransactionResponseDto>();
            Assert.Equal(2.0, unpaidProb!.CalculatedDays, precision: 5);

            using var approveProb = await hrClient.PostAsJsonAsync(
                $"/api/transactions/{unpaidProb.Id}/approve", new { responseMessage = "Approved probation unpaid" });
            Assert.Equal(HttpStatusCode.OK, approveProb.StatusCode);
            var afterProb = await probClient.GetFromJsonAsync<LeaveBalanceDto>("/api/leavebalance/my-balance?asOfDate=2026-10-15");
            Assert.Equal(0.0, afterProb!.LeaveBalance, precision: 5);
        }
        finally
        {
            var empIds = new[] { zeroBalEmpId, probationEmpId };
            var txIds = await db.Transactions.Where(t => empIds.Contains(t.EmployeeId)).Select(t => t.Id).ToListAsync();
            await db.RequestDecisionAudit.Where(a => txIds.Contains(a.TransactionId)).ExecuteDeleteAsync();
            await db.Transactions.Where(t => txIds.Contains(t.Id)).ExecuteDeleteAsync();
            await db.AuthSessions.Where(s => empIds.Contains(s.EmployeeId)).ExecuteDeleteAsync();
            await db.Employees.Where(e => empIds.Contains(e.Id)).ExecuteDeleteAsync();
            zeroClient.Dispose();
            probClient.Dispose();
            hrClient.Dispose();
        }
    }

    [Trait("Category", "Bug2_UnpaidAndBonus")]
    [Fact]
    public async Task Ordinary_employee_cannot_request_bonus_leave_via_create_or_update()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var empClient = await CreateAuthorizedClientAsync(factory, fixture.PrimaryEmployeeId);
        int? pendingId = null;
        try
        {
            // Direct Create with Bonus Leave (Id = 4) -> 400 BadRequest
            var createMarker = "BUG2_BONUS_CREATE_" + Guid.NewGuid().ToString("N")[..8];
            using var bonusCreate = await empClient.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 4, startDate = "2026-11-15", endDate = "2026-11-15",
                leaveRationale = createMarker
            });
            Assert.Equal(HttpStatusCode.BadRequest, bonusCreate.StatusCode);
            Assert.False(await db.Transactions.AnyAsync(t => t.LeaveRationale == createMarker));

            // Create valid Annual Leave, then try updating it to Bonus Leave (Id = 4) -> 400 BadRequest
            using var validCreate = await empClient.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-11-16", endDate = "2026-11-16",
                leaveRationale = "BUG2_VALID_BEFORE_UPDATE"
            });
            Assert.Equal(HttpStatusCode.OK, validCreate.StatusCode);
            pendingId = (await validCreate.Content.ReadFromJsonAsync<TransactionResponseDto>())!.Id;

            using var bonusUpdate = await empClient.PutAsJsonAsync($"/api/transactions/{pendingId}", new
            {
                transactionTypesID = 4, startDate = "2026-11-16", endDate = "2026-11-16",
                leaveRationale = "BUG2_BONUS_UPDATE"
            });
            Assert.Equal(HttpStatusCode.BadRequest, bonusUpdate.StatusCode);
            var persisted = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == pendingId);
            Assert.Equal(2, persisted.TransactionTypesID);
        }
        finally
        {
            if (pendingId.HasValue)
                await db.Transactions.Where(t => t.Id == pendingId).ExecuteDeleteAsync();
            empClient.Dispose();
        }
    }

    [Trait("Category", "Bug2_DemoSeeder")]
    [Fact]
    public async Task DemoDataSeeder_RunAsync_completes_end_to_end_and_is_idempotent_on_isolated_database()
    {
        await using var isolated = await IsolatedRmsDatabaseFixture.CreateFreshEmptyMigratedDatabaseAsync("DemoSeed");
        await using (var setupDb = isolated.CreateDbContext())
        {
            await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
                setupDb, "SEED-HR-01", "Seed HR Admin", 10, 2, EmployeeRole.Manager, null, new DateTime(2020, 1, 1));
        }

        using var factory = isolated.CreateFactory(environment: "Development");
        // First full RunAsync execution (employees + 6 pending employee requests + 2 audited admin bonus grants)
        await DemoDataSeeder.RunAsync(factory.Services, nonInteractivePassword: "DemoSeedPassword9", allowDisposableDatabase: true);

        await using (var verifyDb = isolated.CreateDbContext())
        {
            var demoEmployees = await verifyDb.Employees.AsNoTracking()
                .Where(e => DemoDataSeeder.PlannedEmployeeCodes.Contains(e.Code)).ToListAsync();
            Assert.Equal(DemoDataSeeder.PlannedEmployeeCount, demoEmployees.Count);

            var demoEmployeeIds = demoEmployees.Select(e => e.Id).ToArray();
            var demoTransactions = await verifyDb.Transactions.AsNoTracking()
                .Where(t => demoEmployeeIds.Contains(t.EmployeeId)).ToListAsync();
            Assert.Equal(DemoDataSeeder.PlannedRequestCount, demoTransactions.Count);

            var pendingNormal = demoTransactions.Where(t => t.TransactionTypesID != 4).ToList();
            Assert.Equal(6, pendingNormal.Count);
            Assert.All(pendingNormal, t => Assert.Equal(TransactionStatus.Pending, t.StatusID));

            var bonusGrants = demoTransactions.Where(t => t.TransactionTypesID == 4).ToList();
            Assert.Equal(2, bonusGrants.Count);
            Assert.All(bonusGrants, t => Assert.Equal(TransactionStatus.ApprovedByHR, t.StatusID));

            var bonusIds = bonusGrants.Select(t => t.Id).ToArray();
            var audits = await verifyDb.RequestDecisionAudit.AsNoTracking()
                .Where(a => bonusIds.Contains(a.TransactionId)).ToListAsync();
            Assert.Equal(2, audits.Count);
            Assert.All(audits, a =>
            {
                Assert.Equal("Approve", a.Action);
                Assert.Equal(TransactionStatus.ApprovedByHR, a.ToStatusId);
            });
        }

        // Second RunAsync execution must be idempotent without duplicating records
        await DemoDataSeeder.RunAsync(factory.Services, nonInteractivePassword: "DemoSeedPassword9", allowDisposableDatabase: true);
        await using (var verifyDb2 = isolated.CreateDbContext())
        {
            var demoEmployeeIds = await verifyDb2.Employees.AsNoTracking()
                .Where(e => DemoDataSeeder.PlannedEmployeeCodes.Contains(e.Code))
                .Select(e => e.Id).ToArrayAsync();
            Assert.Equal(DemoDataSeeder.PlannedEmployeeCount, demoEmployeeIds.Length);
            Assert.Equal(DemoDataSeeder.PlannedRequestCount,
                await verifyDb2.Transactions.CountAsync(t => demoEmployeeIds.Contains(t.EmployeeId)));
        }
    }

    // -------------------------------------------------------------------------
    // BUG 3 — Sick Leave & HalfDay Duration + Balance Non-Deduction (API Integration)
    // -------------------------------------------------------------------------

    [Trait("Category", "Bug3_SickLeaveDuration")]
    [Fact]
    public async Task Sick_leave_and_half_day_return_actual_calculatedDays_and_sick_leave_does_not_deduct_balance()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG3_EMP_" + Guid.NewGuid().ToString("N")[..8], "Sick Leave Test Employee",
            7, 2, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        var empClient = await CreateAuthorizedClientAsync(factory, empId);
        var hrClient = await CreateAuthorizedClientAsync(factory, fixture.HrEmployeeId);
        try
        {
            var before = await empClient.GetFromJsonAsync<LeaveBalanceDto>("/api/leavebalance/my-balance?asOfDate=2026-12-31");
            Assert.NotNull(before);

            // 1-day Sick Leave -> calculatedDays == 1.0
            using var sick1Form = BuildSickLeaveMultipart("2026-10-01", "2026-10-01", "BUG3_SICK_1D");
            using var sick1Resp = await empClient.PostAsync("/api/transactions/with-documents", sick1Form);
            Assert.Equal(HttpStatusCode.OK, sick1Resp.StatusCode);
            var sick1 = await sick1Resp.Content.ReadFromJsonAsync<TransactionResponseDto>();
            Assert.Equal(1.0, sick1!.CalculatedDays, precision: 5);

            // 3-day Sick Leave -> calculatedDays == 3.0
            using var sick3Form = BuildSickLeaveMultipart("2026-10-05", "2026-10-07", "BUG3_SICK_3D");
            using var sick3Resp = await empClient.PostAsync("/api/transactions/with-documents", sick3Form);
            Assert.Equal(HttpStatusCode.OK, sick3Resp.StatusCode);
            var sick3 = await sick3Resp.Content.ReadFromJsonAsync<TransactionResponseDto>();
            Assert.Equal(3.0, sick3!.CalculatedDays, precision: 5);

            // Approve both Sick Leave requests and confirm balance is UNCHANGED
            Assert.Equal(HttpStatusCode.OK, (await hrClient.PostAsJsonAsync(
                $"/api/transactions/{sick1.Id}/approve", new { responseMessage = "ok" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await hrClient.PostAsJsonAsync(
                $"/api/transactions/{sick3.Id}/approve", new { responseMessage = "ok" })).StatusCode);

            var afterSick = await empClient.GetFromJsonAsync<LeaveBalanceDto>("/api/leavebalance/my-balance?asOfDate=2026-12-31");
            Assert.Equal(before!.LeaveBalance, afterSick!.LeaveBalance, precision: 5);
            Assert.Equal(before.LeaveUsed, afterSick.LeaveUsed, precision: 5);

            // Read back via GET /api/transactions/{id} -> still returns 3.0
            var fetchedSick3 = await empClient.GetFromJsonAsync<TransactionResponseDto>($"/api/transactions/{sick3.Id}");
            Assert.Equal(3.0, fetchedSick3!.CalculatedDays, precision: 5);

            // HalfDay (Type 3) -> calculatedDays == 0.5 and deducts 0.5 after approval
            using var halfResp = await empClient.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 3, startDate = "2026-10-12", endDate = "2026-10-12",
                leaveRationale = "BUG3_HALF_DAY"
            });
            Assert.Equal(HttpStatusCode.OK, halfResp.StatusCode);
            var half = await halfResp.Content.ReadFromJsonAsync<TransactionResponseDto>();
            Assert.Equal(0.5, half!.CalculatedDays, precision: 5);

            Assert.Equal(HttpStatusCode.OK, (await hrClient.PostAsJsonAsync(
                $"/api/transactions/{half.Id}/approve", new { responseMessage = "ok" })).StatusCode);
            var afterHalf = await empClient.GetFromJsonAsync<LeaveBalanceDto>("/api/leavebalance/my-balance?asOfDate=2026-12-31");
            Assert.Equal(-0.5, afterHalf!.LeaveBalance - before.LeaveBalance, precision: 5);
        }
        finally
        {
            var txIds = await db.Transactions.Where(t => t.EmployeeId == empId).Select(t => t.Id).ToListAsync();
            await db.MedicalDocuments.Where(d => txIds.Contains(d.TransactionId)).ExecuteDeleteAsync();
            await db.RequestDecisionAudit.Where(a => txIds.Contains(a.TransactionId)).ExecuteDeleteAsync();
            await db.Transactions.Where(t => txIds.Contains(t.Id)).ExecuteDeleteAsync();
            await db.AuthSessions.Where(s => s.EmployeeId == empId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
            empClient.Dispose();
            hrClient.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // BUG 4 — ResponseMessage Persistence (500 / 501 / 1000 valid, 1001 -> 400)
    // -------------------------------------------------------------------------

    [Trait("Category", "Bug4_ResponseMessage")]
    [Theory]
    [InlineData(500, true)]
    [InlineData(501, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public async Task ResponseMessage_persists_up_to_1000_chars_in_both_tables_and_rejects_1001_with_400(
        int length, bool shouldSucceed)
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG4_EMP_" + Guid.NewGuid().ToString("N")[..8], "ResponseMsg Test Employee",
            7, 2, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        var txId = await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
            db, empId, 2, new DateTime(2026, 11, 1), new DateTime(2026, 11, 1),
            TransactionStatus.Pending, "BUG4_RESP_MSG_" + length);
        var hrClient = await CreateAuthorizedClientAsync(factory, fixture.HrEmployeeId);
        try
        {
            var message = new string('M', length);
            using var response = await hrClient.PostAsJsonAsync(
                $"/api/transactions/{txId}/approve", new { responseMessage = message });

            if (shouldSucceed)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var tx = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == txId);
                var audit = await db.RequestDecisionAudit.AsNoTracking().SingleAsync(a => a.TransactionId == txId);
                Assert.Equal(message, tx.ResponseMessage);
                Assert.Equal(message, audit.ResponseMessage);
            }
            else
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                var tx = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == txId);
                Assert.Equal(TransactionStatus.Pending, tx.StatusID);
                Assert.Equal(0, await db.RequestDecisionAudit.CountAsync(a => a.TransactionId == txId));
            }
        }
        finally
        {
            await db.RequestDecisionAudit.Where(a => a.TransactionId == txId).ExecuteDeleteAsync();
            await db.Transactions.Where(t => t.Id == txId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
            hrClient.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // BUG 5 — Cross-Year Validation, Probation Guard, Monthly Accrual & Locks
    // -------------------------------------------------------------------------

    [Trait("Category", "Bug5_CrossYearValidation")]
    [Fact]
    public async Task Cross_year_December_to_January_validates_each_year_segment_independently_with_monthly_accrual()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Level B (24/yr => 2.0/month). By Dec 2026: 24.0 available. By Jan 2027: 2.0 available.
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG5_XY_" + Guid.NewGuid().ToString("N")[..8], "Cross-Year Employee",
            7, 2, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        var client = await CreateAuthorizedClientAsync(factory, empId);
        try
        {
            // Dec 28..Jan 4 (4 days in Dec 2026 <= 24.0, 4 days in Jan 2027 > 2.0 Jan accrual) -> REJECTED
            using var tooLongJan = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-12-28", endDate = "2027-01-04",
                leaveRationale = "BUG5_DEC_JAN_EXCEEDS_JAN"
            });
            Assert.Equal(HttpStatusCode.BadRequest, tooLongJan.StatusCode);

            // Dec 28..Jan 2 (4 days in Dec 2026 <= 24.0, 2 days in Jan 2027 <= 2.0 Jan accrual) -> SUCCEEDS
            using var validCrossYear = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-12-28", endDate = "2027-01-02",
                leaveRationale = "BUG5_DEC_JAN_VALID"
            });
            Assert.Equal(HttpStatusCode.OK, validCrossYear.StatusCode);
            var createdId = (await validCrossYear.Content.ReadFromJsonAsync<TransactionResponseDto>())!.Id;

            // Update the same pending request to Dec 29..Jan 2 (excludedTransactionId avoids double counting) -> SUCCEEDS
            using var validEdit = await client.PutAsJsonAsync($"/api/transactions/{createdId}", new
            {
                transactionTypesID = 2, startDate = "2026-12-29", endDate = "2027-01-02",
                leaveRationale = "BUG5_DEC_JAN_EDITED"
            });
            Assert.Equal(HttpStatusCode.OK, validEdit.StatusCode);
        }
        finally
        {
            await db.Transactions.Where(t => t.EmployeeId == empId).ExecuteDeleteAsync();
            await db.AuthSessions.Where(s => s.EmployeeId == empId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
            client.Dispose();
        }
    }

    [Trait("Category", "Bug5_CrossYearValidation")]
    [Fact]
    public async Task December_only_and_January_only_requests_enforce_monthly_accrual_without_spending_future_yearEnd()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Level B = 2.0/month => Jan 2027 has 2.0 days, Dec 2026 has 24.0 days.
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG5_MO_" + Guid.NewGuid().ToString("N")[..8], "Monthly Accrual Employee",
            7, 2, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        var client = await CreateAuthorizedClientAsync(factory, empId);
        try
        {
            // December-only request (5 days <= 24.0) -> SUCCEEDS
            using var decOnly = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-12-10", endDate = "2026-12-14",
                leaveRationale = "BUG5_DEC_ONLY"
            });
            Assert.Equal(HttpStatusCode.OK, decOnly.StatusCode);

            // January-only request exceeding Jan monthly accrual (3 days > 2.0) -> REJECTED (proves yearEnd Dec 31 is NOT used)
            using var janTooMany = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2027-01-05", endDate = "2027-01-07",
                leaveRationale = "BUG5_JAN_TOO_MANY"
            });
            Assert.Equal(HttpStatusCode.BadRequest, janTooMany.StatusCode);

            // January-only request within Jan monthly accrual (2 days <= 2.0) -> SUCCEEDS
            using var janValid = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2027-01-05", endDate = "2027-01-06",
                leaveRationale = "BUG5_JAN_VALID"
            });
            Assert.Equal(HttpStatusCode.OK, janValid.StatusCode);
        }
        finally
        {
            await db.Transactions.Where(t => t.EmployeeId == empId).ExecuteDeleteAsync();
            await db.AuthSessions.Where(s => s.EmployeeId == empId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
            client.Dispose();
        }
    }

    [Trait("Category", "Bug5_CrossYearValidation")]
    [Fact]
    public async Task Stale_previous_year_pending_does_not_reduce_current_year_while_overlapping_pending_clips_per_year()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Level B = 24/yr (2.0/mo).
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG5_STALE_" + Guid.NewGuid().ToString("N")[..8], "Stale Pending Employee",
            7, 2, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        var client = await CreateAuthorizedClientAsync(factory, empId);
        try
        {
            // Stale 20-day pending request from 2025 (does not touch 2026)
            await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
                db, empId, 2, new DateTime(2025, 11, 1), new DateTime(2025, 11, 20),
                TransactionStatus.Pending, "BUG5_STALE_2025");

            // Requesting 20 days in Dec 2026 (20 <= 24.0) MUST SUCCEED because 2025 pending is excluded
            using var dec2026 = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-12-01", endDate = "2026-12-20",
                leaveRationale = "BUG5_2026_NOT_BLOCKED_BY_2025"
            });
            Assert.Equal(HttpStatusCode.OK, dec2026.StatusCode);

            // Add a genuine cross-year pending request: 2026-12-29..2027-01-02 (3 days in 2026, 2 days in 2027)
            // Total in 2026 becomes 20 + 3 = 23 <= 24.0; total in 2027 becomes 2 <= 2.0 -> SUCCEEDS
            using var crossPending = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-12-29", endDate = "2027-01-02",
                leaveRationale = "BUG5_GENUINE_CROSS_PENDING"
            });
            Assert.Equal(HttpStatusCode.OK, crossPending.StatusCode);

            // In 2026, 1 day still remains (24 - 20 - 3 = 1). If cross-year pending wasn't clipped, 5 days would be counted and this would fail!
            using var decRemainingOne = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-12-25", endDate = "2026-12-25",
                leaveRationale = "BUG5_2026_LAST_DAY"
            });
            Assert.Equal(HttpStatusCode.OK, decRemainingOne.StatusCode);

            // In Jan 2027, 2 days are already reserved by the clipped 2027 portion (Jan 1..Jan 2) -> 1 more day in Jan 2027 MUST FAIL
            using var janExhausted = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2027-01-10", endDate = "2027-01-10",
                leaveRationale = "BUG5_2027_RESERVED_OUT"
            });
            Assert.Equal(HttpStatusCode.BadRequest, janExhausted.StatusCode);
        }
        finally
        {
            await db.Transactions.Where(t => t.EmployeeId == empId).ExecuteDeleteAsync();
            await db.AuthSessions.Where(s => s.EmployeeId == empId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
            client.Dispose();
        }
    }

    [Trait("Category", "Bug5_CrossYearValidation")]
    [Fact]
    public async Task Probation_employee_cannot_bypass_probation_by_using_yearEnd_accrual()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Hired 2026-03-01 (Level B): by Dec 31 2026 would have 6.0 days, but in April 2026 is in 6-month probation (0.0 days).
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG5_PROB_" + Guid.NewGuid().ToString("N")[..8], "Probation Guard Employee",
            7, 2, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2026, 3, 1));
        var client = await CreateAuthorizedClientAsync(factory, empId);
        try
        {
            using var probationPaid = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-04-10", endDate = "2026-04-11",
                leaveRationale = "BUG5_PROBATION_BYPASS_ATTEMPT"
            });
            Assert.Equal(HttpStatusCode.BadRequest, probationPaid.StatusCode);
            Assert.False(await db.Transactions.AnyAsync(t => t.EmployeeId == empId));
        }
        finally
        {
            await db.Transactions.Where(t => t.EmployeeId == empId).ExecuteDeleteAsync();
            await db.AuthSessions.Where(s => s.EmployeeId == empId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
            client.Dispose();
        }
    }

    [Trait("Category", "Bug5_CrossYearValidation")]
    [Fact]
    public async Task Different_balances_across_years_reject_when_first_year_exhausted_even_if_second_year_sufficient()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Level A = 15/yr. Exhaust all 15 days in 2026; 2027 Jan still has 1.5 days accrued.
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG5_DIFF_" + Guid.NewGuid().ToString("N")[..8], "Different Year Balance Employee",
            7, 1, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
            db, empId, 2, new DateTime(2026, 7, 1), new DateTime(2026, 7, 15),
            TransactionStatus.ApprovedByHR, "BUG5_EXHAUST_2026");
        var client = await CreateAuthorizedClientAsync(factory, empId);
        try
        {
            // Dec 31..Jan 1 needs 1 day in 2026 (0 available!) and 1 day in 2027 (1.5 available) -> REJECTED
            using var resp = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2026-12-31", endDate = "2027-01-01",
                leaveRationale = "BUG5_YEAR1_INSUFFICIENT"
            });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
        finally
        {
            await db.Transactions.Where(t => t.EmployeeId == empId).ExecuteDeleteAsync();
            await db.AuthSessions.Where(s => s.EmployeeId == empId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
            client.Dispose();
        }
    }

    [Trait("Category", "Bug5_Concurrency")]
    [Fact]
    public async Task Concurrent_create_and_update_for_same_employee_cannot_overspend_balance()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Level B => Jan 2027 accrued balance = 2.0 days.
        var empId = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, "BUG5_RACE_" + Guid.NewGuid().ToString("N")[..8], "Race Lock Employee",
            7, 2, EmployeeRole.Employee, fixture.ManagerEmployeeId, new DateTime(2020, 1, 1));
        var existingId = await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
            db, empId, 2, new DateTime(2027, 1, 5), new DateTime(2027, 1, 5),
            TransactionStatus.Pending, "BUG5_RACE_EXISTING");
        var client = await CreateAuthorizedClientAsync(factory, empId);
        try
        {
            // Simultaneously: expand existing request from 1 -> 2 days AND create a new 1-day request in Jan 2027.
            // Total would be 3 > 2.0, so at most ONE may succeed.
            var updateTask = client.PutAsJsonAsync($"/api/transactions/{existingId}", new
            {
                transactionTypesID = 2, startDate = "2027-01-05", endDate = "2027-01-06",
                leaveRationale = "BUG5_RACE_EXPAND"
            });
            var createTask = client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 2, startDate = "2027-01-10", endDate = "2027-01-10",
                leaveRationale = "BUG5_RACE_NEW"
            });
            var responses = await Task.WhenAll(updateTask, createTask);
            try
            {
                Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
                Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.BadRequest));
            }
            finally { foreach (var r in responses) r.Dispose(); }

            var totalDays = (await db.Transactions.AsNoTracking()
                .Where(t => t.EmployeeId == empId && t.StatusID == TransactionStatus.Pending)
                .ToListAsync())
                .Sum(t => (t.EndDate.Date - t.StartDate.Date).Days + 1);
            Assert.Equal(2, totalDays);
        }
        finally
        {
            await db.Transactions.Where(t => t.EmployeeId == empId).ExecuteDeleteAsync();
            await db.AuthSessions.Where(s => s.EmployeeId == empId).ExecuteDeleteAsync();
            await db.Employees.Where(e => e.Id == empId).ExecuteDeleteAsync();
            client.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // BUG 6 — Soft-Deleted Manager Reassignment, Unrelated Updates & Consistency
    // -------------------------------------------------------------------------

    [Trait("Category", "Bug6_SoftDeletedManager")]
    [Fact]
    public async Task Soft_deleted_manager_reassignment_unrelated_updates_and_role_consistency_work_end_to_end()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var suffix = Guid.NewGuid().ToString("N")[..6];

        var activeMgrA = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, $"B6_MA_{suffix}", "Active Manager A", 7, 2, EmployeeRole.Manager, null, new DateTime(2020, 1, 1));
        var activeMgrB = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, $"B6_MB_{suffix}", "Active Manager B", 7, 2, EmployeeRole.Employee, null, new DateTime(2020, 1, 1));
        var deletedMgr = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, $"B6_MD_{suffix}", "Deleted Former Manager", 7, 2, EmployeeRole.Manager, null, new DateTime(2020, 1, 1), isDeleted: true);
        var otherDeletedMgr = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, $"B6_MD2_{suffix}", "Other Inactive Manager", 7, 2, EmployeeRole.Employee, null, new DateTime(2020, 1, 1), isDeleted: true);

        var empWithDeletedMgr = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, $"B6_E1_{suffix}", "Report Of Deleted Mgr", 7, 1, EmployeeRole.Employee, deletedMgr, new DateTime(2021, 1, 1));
        var empWithActiveMgr = await IsolatedRmsDatabaseFixture.InsertEmployeeAsync(
            db, $"B6_E2_{suffix}", "Report Of Active Mgr", 7, 1, EmployeeRole.Employee, activeMgrA, new DateTime(2021, 1, 1));

        var hrClient = await CreateAuthorizedClientAsync(factory, fixture.HrEmployeeId);
        try
        {
            // 1. Update unrelated field (Name) while retaining existing soft-deleted ManagerId -> 200 OK
            using var retainUpdate = await hrClient.PutAsJsonAsync($"/api/employees/{empWithDeletedMgr}", new
            {
                code = $"B6_E1_{suffix}", name = "Updated Name Retaining Deleted Mgr",
                dateOfEmployment = new DateTime(2021, 1, 1), employeeRole = 0,
                employeeLevelId = 1, managerId = deletedMgr, departmentID = 7
            });
            Assert.Equal(HttpStatusCode.OK, retainUpdate.StatusCode);
            var afterRetain = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == empWithDeletedMgr);
            Assert.Equal("Updated Name Retaining Deleted Mgr", afterRetain.Name);
            Assert.Equal(deletedMgr, afterRetain.ManagerId);

            // 2. Attempting to assign a DIFFERENT inactive employee as new manager -> 400 BadRequest
            using var assignOtherDeleted = await hrClient.PutAsJsonAsync($"/api/employees/{empWithDeletedMgr}", new
            {
                code = $"B6_E1_{suffix}", name = "Updated Name Retaining Deleted Mgr",
                dateOfEmployment = new DateTime(2021, 1, 1), employeeRole = 0,
                employeeLevelId = 1, managerId = otherDeletedMgr, departmentID = 7
            });
            Assert.Equal(HttpStatusCode.BadRequest, assignOtherDeleted.StatusCode);

            // 3. Reassign from soft-deleted manager to active manager B -> 200 OK and B promoted to Manager
            using var reassignToActive = await hrClient.PutAsJsonAsync($"/api/employees/{empWithDeletedMgr}", new
            {
                code = $"B6_E1_{suffix}", name = "Reassigned To Active Mgr B",
                dateOfEmployment = new DateTime(2021, 1, 1), employeeRole = 0,
                employeeLevelId = 1, managerId = activeMgrB, departmentID = 7
            });
            Assert.Equal(HttpStatusCode.OK, reassignToActive.StatusCode);
            Assert.Equal(EmployeeRole.Manager,
                await db.Employees.AsNoTracking().Where(e => e.Id == activeMgrB).Select(e => e.EmployeeRole).SingleAsync());

            // 4. Clear ManagerId (set to null) -> 200 OK and B demoted back to Employee (no active reports left)
            using var clearMgr = await hrClient.PutAsJsonAsync($"/api/employees/{empWithDeletedMgr}", new
            {
                code = $"B6_E1_{suffix}", name = "Cleared Manager",
                dateOfEmployment = new DateTime(2021, 1, 1), employeeRole = 0,
                employeeLevelId = 1, managerId = (int?)null, departmentID = 7
            });
            Assert.Equal(HttpStatusCode.OK, clearMgr.StatusCode);
            Assert.Null(await db.Employees.AsNoTracking().Where(e => e.Id == empWithDeletedMgr).Select(e => e.ManagerId).SingleAsync());
            Assert.Equal(EmployeeRole.Employee,
                await db.Employees.AsNoTracking().Where(e => e.Id == activeMgrB).Select(e => e.EmployeeRole).SingleAsync());

            // 5. Reassign from active manager A to active manager B -> A demoted, B promoted
            using var activeToActive = await hrClient.PutAsJsonAsync($"/api/employees/{empWithActiveMgr}", new
            {
                code = $"B6_E2_{suffix}", name = "Moved Active A To Active B",
                dateOfEmployment = new DateTime(2021, 1, 1), employeeRole = 0,
                employeeLevelId = 1, managerId = activeMgrB, departmentID = 7
            });
            Assert.Equal(HttpStatusCode.OK, activeToActive.StatusCode);
            Assert.Equal(EmployeeRole.Employee,
                await db.Employees.AsNoTracking().Where(e => e.Id == activeMgrA).Select(e => e.EmployeeRole).SingleAsync());
            Assert.Equal(EmployeeRole.Manager,
                await db.Employees.AsNoTracking().Where(e => e.Id == activeMgrB).Select(e => e.EmployeeRole).SingleAsync());

            // 6. Soft-deleting B's last active direct report automatically demotes B to Employee
            using var deleteReport = await hrClient.DeleteAsync($"/api/employees/{empWithActiveMgr}");
            Assert.Equal(HttpStatusCode.OK, deleteReport.StatusCode);
            Assert.Equal(EmployeeRole.Employee,
                await db.Employees.AsNoTracking().Where(e => e.Id == activeMgrB).Select(e => e.EmployeeRole).SingleAsync());

            // 7. RecalculateAllManagers only considers active direct reports (B stays Employee despite deleted report pointing to B)
            using var recalc = await hrClient.PostAsync("/api/employees/recalculate-managers", null);
            Assert.Equal(HttpStatusCode.OK, recalc.StatusCode);
            Assert.Equal(EmployeeRole.Employee,
                await db.Employees.AsNoTracking().Where(e => e.Id == activeMgrB).Select(e => e.EmployeeRole).SingleAsync());
        }
        finally
        {
            var ids = new[] { empWithDeletedMgr, empWithActiveMgr, activeMgrA, activeMgrB, deletedMgr, otherDeletedMgr };
            await db.Employees.Where(e => ids.Contains(e.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.ManagerId, (int?)null));
            await db.Employees.Where(e => ids.Contains(e.Id)).ExecuteDeleteAsync();
            hrClient.Dispose();
        }
    }
}
