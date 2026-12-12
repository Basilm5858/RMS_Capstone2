using Microsoft.EntityFrameworkCore;
using RMS_BACKEND.Data;
using RMS_BACKEND.Models;

namespace RMS_BACKEND.Services;

public sealed class TransactionRequestValidator(
    ApplicationDbContext db,
    ILeaveBalanceService balances,
    ILeaveCalculationService calculations)
{
    public const string OverlapErrorMessage = "Request overlaps an existing active request";

    private static readonly int[] ActiveOverlapStatuses =
    [
        TransactionStatus.Pending,
        TransactionStatus.PendingHR,
        TransactionStatus.ApprovedByHR
    ];

    public Task<bool> HasActiveOverlapAsync(
        int employeeId,
        DateTime start,
        DateTime end,
        int? excludeTransactionId = null,
        CancellationToken cancellationToken = default)
    {
        var startDay = start.Date;
        var endExclusive = end.Date.AddDays(1);
        return db.Transactions.AsNoTracking().AnyAsync(t =>
            t.EmployeeId == employeeId &&
            t.Id != excludeTransactionId &&
            ActiveOverlapStatuses.Contains(t.StatusID) &&
            t.StartDate < endExclusive &&
            t.EndDate >= startDay,
            cancellationToken);
    }

    public async Task ValidateAsync(Employee employee, int typeId, DateTime start,
        DateTime end, int? substituteId, string? rationale, int? excludeTransactionId = null)
    {
        if (start == default || end == default || end.Date < start.Date)
            throw new ArgumentException("End date must be on or after start date");
        if (start.Date.Year < 2000 || end.Date.Year > 2100)
            throw new ArgumentException("Request dates are outside the supported range");
        if (string.IsNullOrWhiteSpace(rationale) || rationale.Length > 500)
            throw new ArgumentException("A reason of at most 500 characters is required");

        var type = await db.TransactionTypes.AsNoTracking().FirstOrDefaultAsync(t => t.Id == typeId);
        if (type is null) throw new ArgumentException("Unknown leave type");
        if (type.Id == 4)
            throw new ArgumentException("Bonus leave must be granted through an authorized HR workflow and cannot be self-requested");

        if (substituteId.HasValue)
        {
            var substitute = await db.Employees.AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == substituteId.Value && !e.IsDeleted);
            if (substitute is null || substitute.Id == employee.Id ||
                substitute.DepartmentID != employee.DepartmentID ||
                substitute.EmployeeRole != EmployeeRole.Employee)
                throw new ArgumentException("Substitute must be an active colleague in the same department");
        }

        var startDay = start.Date;
        if (await HasActiveOverlapAsync(employee.Id, start, end, excludeTransactionId))
            throw new ArgumentException(OverlapErrorMessage);

        if (type.Sign >= 0) return;

        for (var year = startDay.Year; year <= end.Date.Year; year++)
        {
            var yearStart = new DateTime(year, 1, 1);
            var yearEnd = new DateTime(year, 12, 31);
            var segmentStart = startDay > yearStart ? startDay : yearStart;
            var segmentEnd = end.Date < yearEnd ? end.Date : yearEnd;
            var requestedDays = -calculations.CalculateBalanceImpact(
                new Transaction { StartDate = segmentStart, EndDate = segmentEnd }, type);
            var balance = await balances.GetLeaveBalanceAsync(employee.Id, segmentEnd);
            var pending = await db.Transactions.AsNoTracking()
                .Include(t => t.TransactionType)
                .Where(t => t.EmployeeId == employee.Id && t.Id != excludeTransactionId &&
                    (t.StatusID == TransactionStatus.Pending || t.StatusID == TransactionStatus.PendingHR) &&
                    t.StartDate < yearEnd.AddDays(1) && t.EndDate >= yearStart)
                .ToListAsync();
            var reservedDays = pending.Sum(t =>
            {
                var pendingStart = t.StartDate.Date > yearStart ? t.StartDate.Date : yearStart;
                var pendingEnd = t.EndDate.Date < yearEnd ? t.EndDate.Date : yearEnd;
                return Math.Max(0, -calculations.CalculateBalanceImpact(
                    new Transaction { StartDate = pendingStart, EndDate = pendingEnd }, t.TransactionType!));
            });
            if (requestedDays + reservedDays > balance.LeaveBalance + 0.00001)
                throw new ArgumentException("Insufficient available leave balance");
        }
    }
}
