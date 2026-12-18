using Microsoft.EntityFrameworkCore;
using RMS_BACKEND.Data;
using RMS_BACKEND.DTOs;
using RMS_BACKEND.Models;

namespace RMS_BACKEND.Services
{
    public interface ILeaveCalendarService
    {
        Task<LeaveCalendarResponseDto> GetCalendarAsync(
            int requestingEmployeeId,
            string role,
            DateTime? startDate,
            DateTime? endDate,
            int? employeeId = null,
            int? departmentId = null,
            int? transactionTypeId = null,
            int? statusId = null,
            bool includeCancelledOrRejected = false);
    }

    /// <summary>
    /// Builds role-scoped leave calendar data and leave type color legend.
    /// Designed to be straightforward and easy for a Junior Developer to maintain.
    /// </summary>
    public class LeaveCalendarService : ILeaveCalendarService
    {
        private static readonly string[] Palette =
        [
            "#2563EB", // Blue
            "#EA580C", // Orange
            "#7C3AED", // Purple
            "#0D9488", // Teal
            "#16A34A", // Green
            "#DB2777"  // Pink
        ];

        private readonly ApplicationDbContext _context;
        private readonly ILeaveCalculationService _calculationService;

        public LeaveCalendarService(
            ApplicationDbContext context,
            ILeaveCalculationService calculationService)
        {
            _context = context;
            _calculationService = calculationService;
        }

        public async Task<LeaveCalendarResponseDto> GetCalendarAsync(
            int requestingEmployeeId,
            string role,
            DateTime? startDate,
            DateTime? endDate,
            int? employeeId = null,
            int? departmentId = null,
            int? transactionTypeId = null,
            int? statusId = null,
            bool includeCancelledOrRejected = false)
        {
            var anchor = startDate?.Date ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            var rangeStart = new DateTime(anchor.Year, anchor.Month, 1);
            var rangeEnd = endDate?.Date ?? rangeStart.AddMonths(1).AddDays(-1);

            if (rangeEnd < rangeStart)
                throw new ArgumentException("End date must be on or after start date.");

            // Build legend dynamically from configured TransactionTypes
            var leaveTypes = await _context.TransactionTypes
                .AsNoTracking()
                .OrderBy(tt => tt.Id)
                .ToListAsync();

            var colorByTypeId = new Dictionary<int, string>();
            var legend = new List<LeaveTypeLegendItemDto>();

            for (int i = 0; i < leaveTypes.Count; i++)
            {
                var leaveType = leaveTypes[i];
                var color = ResolveColorForLeaveType(leaveType, i);
                colorByTypeId[leaveType.Id] = color;
                legend.Add(new LeaveTypeLegendItemDto
                {
                    Id = leaveType.Id,
                    Name = leaveType.Name,
                    ColorHex = color
                });
            }

            // Include requests that overlap the requested date window (even if they start before rangeStart)
            var rangeEndExclusive = rangeEnd.AddDays(1);
            var query = _context.Transactions
                .AsNoTracking()
                .Include(t => t.Employee)
                    .ThenInclude(e => e!.Department)
                .Include(t => t.TransactionType)
                .Include(t => t.Status)
                .Where(t => t.StartDate < rangeEndExclusive && t.EndDate >= rangeStart);

            string scopeLabel;
            if (role == "Employee")
            {
                scopeLabel = "Personal";
                query = query.Where(t => t.EmployeeId == requestingEmployeeId);
            }
            else if (role == "Manager")
            {
                scopeLabel = "Department";
                var teamIds = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.ManagerId == requestingEmployeeId && !e.IsDeleted)
                    .Select(e => e.Id)
                    .ToListAsync();
                teamIds.Add(requestingEmployeeId);
                query = query.Where(t => teamIds.Contains(t.EmployeeId));
            }
            else if (role is "HR" or "Board")
            {
                scopeLabel = "School-Wide";
            }
            else
            {
                throw new UnauthorizedAccessException("Unknown role");
            }

            if (employeeId.HasValue)
            {
                if (role == "Employee" && employeeId.Value != requestingEmployeeId)
                    throw new UnauthorizedAccessException("Cannot view another employee's calendar.");

                query = query.Where(t => t.EmployeeId == employeeId.Value);
            }

            if (departmentId.HasValue)
            {
                query = query.Where(t => t.Employee != null && t.Employee.DepartmentID == departmentId.Value);
            }

            if (transactionTypeId.HasValue)
            {
                query = query.Where(t => t.TransactionTypesID == transactionTypeId.Value);
            }

            if (statusId.HasValue)
            {
                query = query.Where(t => t.StatusID == statusId.Value);
            }
            else if (!includeCancelledOrRejected)
            {
                // Hide cancelled and rejected requests by default
                query = query.Where(t =>
                    t.StatusID != TransactionStatus.CancelledByEmployee &&
                    t.StatusID != TransactionStatus.RejectedByManager &&
                    t.StatusID != TransactionStatus.RejectedByHR);
            }

            var transactions = await query
                .OrderBy(t => t.StartDate)
                .ThenBy(t => t.Id)
                .ToListAsync();

            var items = transactions.Select(t =>
            {
                var typeColor = colorByTypeId.TryGetValue(t.TransactionTypesID, out var c)
                    ? c
                    : "#2563EB";

                var days = t.TransactionType != null
                    ? Math.Abs(_calculationService.CalculateLeaveDays(t, t.TransactionType))
                    : Math.Max(1, (t.EndDate.Date - t.StartDate.Date).Days + 1);

                return new LeaveCalendarItemDto
                {
                    TransactionId = t.Id,
                    EmployeeId = t.EmployeeId,
                    EmployeeName = t.Employee?.Name ?? string.Empty,
                    EmployeeCode = t.Employee?.Code ?? string.Empty,
                    DepartmentId = t.Employee?.DepartmentID ?? 0,
                    DepartmentName = t.Employee?.Department?.StatusName ?? string.Empty,
                    TransactionTypeId = t.TransactionTypesID,
                    LeaveTypeName = t.TransactionType?.Name ?? string.Empty,
                    LeaveTypeColor = typeColor,
                    StatusId = t.StatusID,
                    StatusName = t.Status?.StatusName ?? string.Empty,
                    StartDate = t.StartDate,
                    EndDate = t.EndDate,
                    TotalDays = days,
                    Scope = scopeLabel
                };
            }).ToList();

            return new LeaveCalendarResponseDto
            {
                Scope = scopeLabel,
                RangeStart = rangeStart,
                RangeEnd = rangeEnd,
                Legend = legend,
                Items = items
            };
        }

        private static string ResolveColorForLeaveType(TransactionType leaveType, int index)
        {
            var lowerName = leaveType.Name.ToLowerInvariant();
            if (lowerName.Contains("annual")) return "#2563EB";
            if (lowerName.Contains("sick")) return "#EA580C";
            if (lowerName.Contains("emergency")) return "#7C3AED";
            if (lowerName.Contains("other")) return "#0D9488";
            return Palette[index % Palette.Length];
        }
    }
}