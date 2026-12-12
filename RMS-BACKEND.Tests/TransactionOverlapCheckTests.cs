using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RMS_BACKEND.Data;
using RMS_BACKEND.Security;
using RMS_BACKEND.Services;
using Xunit;

namespace RMS_BACKEND.Tests;

[Collection(IsolatedRmsDatabaseCollection.Name)]
public sealed class TransactionOverlapCheckTests(IsolatedRmsDatabaseFixture fixture)
{
    private const string Endpoint = "/api/transactions/check-overlap";

    private sealed record OverlapResult(bool HasOverlap, string? Message);

    private static async Task<OverlapResult> PostOverlapCheckAsync(
        HttpClient client,
        string startDate,
        string endDate,
        int? excludeTransactionId = null)
    {
        using var response = await client.PostAsJsonAsync(Endpoint, new
        {
            startDate,
            endDate,
            excludeTransactionId
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<OverlapResult>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(body);
        return body!;
    }

    [Trait("Category", "Validation")]
    [Fact]
    public async Task Check_overlap_requires_authentication_and_forbids_board_and_rejects_invalid_dates()
    {
        using var factory = fixture.CreateFactory();
        using var anonymousClient = factory.CreateClient();
        using var unauthResponse = await anonymousClient.PostAsJsonAsync(Endpoint, new
        {
            startDate = "2027-08-10",
            endDate = "2027-08-12"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResponse.StatusCode);

        using var scope = factory.Services.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();

        using var boardClient = factory.CreateClient();
        boardClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await sessions.IssueAsync(fixture.BoardEmployeeId));
        using var boardResponse = await boardClient.PostAsJsonAsync(Endpoint, new
        {
            startDate = "2027-08-10",
            endDate = "2027-08-12"
        });
        Assert.Equal(HttpStatusCode.Forbidden, boardResponse.StatusCode);

        using var employeeClient = factory.CreateClient();
        employeeClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await sessions.IssueAsync(fixture.PrimaryEmployeeId));
        using var invalidOrder = await employeeClient.PostAsJsonAsync(Endpoint, new
        {
            startDate = "2027-08-15",
            endDate = "2027-08-14"
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidOrder.StatusCode);

        using var outOfRange = await employeeClient.PostAsJsonAsync(Endpoint, new
        {
            startDate = "1999-12-31",
            endDate = "2027-08-14"
        });
        Assert.Equal(HttpStatusCode.BadRequest, outOfRange.StatusCode);
    }

    [Trait("Category", "Validation")]
    [Fact]
    public async Task Check_overlap_matches_exact_backend_date_boundary_and_active_status_semantics()
    {
        using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await sessions.IssueAsync(fixture.PrimaryEmployeeId));

        var marker = "RMS_OVERLAP_CHECK_" + Guid.NewGuid().ToString("N");
        var initialTotalCount = await db.Transactions.AsNoTracking().CountAsync();
        try
        {
            // Active requests for PrimaryEmployee:
            // Pending: 2027-09-10..2027-09-12
            // PendingHR: 2027-10-05..2027-10-06
            // ApprovedByHR (cross-year): 2027-12-30..2028-01-02
            var pendingId = await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
                db, fixture.PrimaryEmployeeId, 2, new DateTime(2027, 9, 10), new DateTime(2027, 9, 12),
                TransactionStatus.Pending, marker);
            await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
                db, fixture.PrimaryEmployeeId, 5, new DateTime(2027, 10, 5), new DateTime(2027, 10, 6),
                TransactionStatus.PendingHR, marker);
            var approvedId = await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
                db, fixture.PrimaryEmployeeId, 2, new DateTime(2027, 12, 30), new DateTime(2028, 1, 2),
                TransactionStatus.ApprovedByHR, marker);

            // Inactive requests for PrimaryEmployee (must NOT trigger overlap):
            await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
                db, fixture.PrimaryEmployeeId, 2, new DateTime(2027, 11, 1), new DateTime(2027, 11, 3),
                TransactionStatus.RejectedByManager, marker);
            await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
                db, fixture.PrimaryEmployeeId, 2, new DateTime(2027, 11, 5), new DateTime(2027, 11, 6),
                TransactionStatus.RejectedByHR, marker);
            await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
                db, fixture.PrimaryEmployeeId, 2, new DateTime(2027, 11, 8), new DateTime(2027, 11, 9),
                TransactionStatus.CancelledByEmployee, marker);

            // Another employee's active request (must NOT affect PrimaryEmployee)
            var otherEmployeeTxId = await IsolatedRmsDatabaseFixture.InsertTransactionAsync(
                db, fixture.ColleagueEmployeeId, 2, new DateTime(2027, 9, 20), new DateTime(2027, 9, 22),
                TransactionStatus.Pending, marker);

            var countAfterSeed = await db.Transactions.AsNoTracking().CountAsync();

            // 1. Non-overlapping date range (including another employee's active dates)
            var nonOverlap = await PostOverlapCheckAsync(client, "2027-09-20", "2027-09-22");
            Assert.False(nonOverlap.HasOverlap);
            Assert.Null(nonOverlap.Message);

            // 2. Full overlap with Pending
            var fullOverlap = await PostOverlapCheckAsync(client, "2027-09-10", "2027-09-12");
            Assert.True(fullOverlap.HasOverlap);
            Assert.Equal(TransactionRequestValidator.OverlapErrorMessage, fullOverlap.Message);

            // 3. Partial overlap (start-side and end-side)
            Assert.True((await PostOverlapCheckAsync(client, "2027-09-08", "2027-09-10")).HasOverlap);
            Assert.True((await PostOverlapCheckAsync(client, "2027-09-12", "2027-09-14")).HasOverlap);

            // 4. New request completely containing existing request
            Assert.True((await PostOverlapCheckAsync(client, "2027-09-09", "2027-09-15")).HasOverlap);

            // 5. Adjacent dates (day immediately before & day immediately after) do NOT overlap
            Assert.False((await PostOverlapCheckAsync(client, "2027-09-07", "2027-09-09")).HasOverlap);
            Assert.False((await PostOverlapCheckAsync(client, "2027-09-13", "2027-09-15")).HasOverlap);

            // 6. PendingHR & ApprovedByHR (cross-year) overlap; Rejected/Cancelled do NOT overlap
            Assert.True((await PostOverlapCheckAsync(client, "2027-10-06", "2027-10-08")).HasOverlap);
            Assert.True((await PostOverlapCheckAsync(client, "2028-01-01", "2028-01-03")).HasOverlap);
            Assert.False((await PostOverlapCheckAsync(client, "2027-11-01", "2027-11-03")).HasOverlap);
            Assert.False((await PostOverlapCheckAsync(client, "2027-11-05", "2027-11-06")).HasOverlap);
            Assert.False((await PostOverlapCheckAsync(client, "2027-11-08", "2027-11-09")).HasOverlap);

            // 7. Edit exclusion: excluding own editable Pending request excludes ONLY itself
            var editSelf = await PostOverlapCheckAsync(client, "2027-09-10", "2027-09-12", pendingId);
            Assert.False(editSelf.HasOverlap);
            var editConflictsWithOtherOwnActive = await PostOverlapCheckAsync(client, "2027-10-05", "2027-10-06", pendingId);
            Assert.True(editConflictsWithOtherOwnActive.HasOverlap);

            // 8. Security: another employee's request ID or non-editable Approved request ID CANNOT bypass overlap
            var spoofOtherEmployeeId = await PostOverlapCheckAsync(client, "2027-09-10", "2027-09-12", otherEmployeeTxId);
            Assert.True(spoofOtherEmployeeId.HasOverlap);
            var spoofNonEditableApprovedId = await PostOverlapCheckAsync(client, "2027-12-30", "2028-01-02", approvedId);
            Assert.True(spoofNonEditableApprovedId.HasOverlap);

            // Verify read-only: zero DB rows created/modified by all check-overlap calls
            Assert.Equal(countAfterSeed, await db.Transactions.AsNoTracking().CountAsync());

            // 10. Authoritative Create and Update endpoints still reject overlaps
            using var createOverlap = await client.PostAsJsonAsync("/api/transactions", new
            {
                transactionTypesID = 5,
                startDate = "2027-09-11",
                endDate = "2027-09-13",
                leaveRationale = marker
            });
            Assert.Equal(HttpStatusCode.BadRequest, createOverlap.StatusCode);
            var createBody = await createOverlap.Content.ReadAsStringAsync();
            Assert.Contains(TransactionRequestValidator.OverlapErrorMessage, createBody);

            using var updateOverlap = await client.PutAsJsonAsync($"/api/transactions/{pendingId}", new
            {
                transactionTypesID = 5,
                startDate = "2027-10-05",
                endDate = "2027-10-06",
                leaveRationale = marker
            });
            Assert.Equal(HttpStatusCode.BadRequest, updateOverlap.StatusCode);
            var updateBody = await updateOverlap.Content.ReadAsStringAsync();
            Assert.Contains(TransactionRequestValidator.OverlapErrorMessage, updateBody);
        }
        finally
        {
            db.Transactions.RemoveRange(await db.Transactions.Where(t => t.LeaveRationale == marker).ToListAsync());
            await db.SaveChangesAsync();
            Assert.Equal(initialTotalCount, await db.Transactions.AsNoTracking().CountAsync());
        }
    }
}
