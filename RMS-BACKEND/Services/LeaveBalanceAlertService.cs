using System.Collections.Concurrent;
using RMS_BACKEND.DTOs;

namespace RMS_BACKEND.Services
{
    public interface ILeaveBalanceAlertService
    {
        AlertThresholdsDto GetThresholds();
        AlertThresholdsDto UpdateThresholds(AlertThresholdsDto thresholds);
        Task<LeaveBalanceAlertsResponseDto> GetMyAlertsAsync(int employeeId, DateTime? asOfDate = null);
        Task<LeaveBalanceAlertsResponseDto> GetHrAlertsAsync(int requestingEmployeeId, string role, string? alertLevel = null, DateTime? asOfDate = null);
    }

    /// <summary>
    /// Evaluates low/critical/exhausted leave balances using LeaveBalanceService
    /// and prevents duplicate alerts unless balance recovers above the threshold first.
    /// </summary>
    public class LeaveBalanceAlertService : ILeaveBalanceAlertService
    {
        private readonly ILeaveBalanceService _leaveBalanceService;
        private readonly object _thresholdLock = new();

        private AlertThresholdsDto _thresholds = new()
        {
            LowThreshold = 5.0,
            CriticalThreshold = 2.0,
            ExhaustedThreshold = 0.0
        };

        // Tracks the last alert state per employee so repeated checks do not spam duplicate alerts
        private static readonly ConcurrentDictionary<int, EmployeeAlertState> AlertStates = new();

        private sealed class EmployeeAlertState
        {
            public string LastAlertLevel { get; set; } = "Normal";
            public double LastNotifiedBalance { get; set; }
            public DateTime LastNotifiedUtc { get; set; }
        }

        public LeaveBalanceAlertService(ILeaveBalanceService leaveBalanceService)
        {
            _leaveBalanceService = leaveBalanceService;
        }

        public AlertThresholdsDto GetThresholds()
        {
            lock (_thresholdLock)
            {
                return new AlertThresholdsDto
                {
                    LowThreshold = _thresholds.LowThreshold,
                    CriticalThreshold = _thresholds.CriticalThreshold,
                    ExhaustedThreshold = _thresholds.ExhaustedThreshold
                };
            }
        }

        public AlertThresholdsDto UpdateThresholds(AlertThresholdsDto thresholds)
        {
            if (thresholds.ExhaustedThreshold < 0)
                throw new ArgumentException("Exhausted threshold cannot be negative.");
            if (thresholds.CriticalThreshold < thresholds.ExhaustedThreshold)
                throw new ArgumentException("Critical threshold must be greater than or equal to exhausted threshold.");
            if (thresholds.LowThreshold < thresholds.CriticalThreshold)
                throw new ArgumentException("Low threshold must be greater than or equal to critical threshold.");

            lock (_thresholdLock)
            {
                _thresholds = new AlertThresholdsDto
                {
                    LowThreshold = thresholds.LowThreshold,
                    CriticalThreshold = thresholds.CriticalThreshold,
                    ExhaustedThreshold = thresholds.ExhaustedThreshold
                };
                return GetThresholds();
            }
        }

        public async Task<LeaveBalanceAlertsResponseDto> GetMyAlertsAsync(int employeeId, DateTime? asOfDate = null)
        {
            var balance = await _leaveBalanceService.GetLeaveBalanceAsync(employeeId, asOfDate);
            var thresholds = GetThresholds();
            var item = EvaluateEmployee(balance, thresholds, DateTime.UtcNow);

            var alerts = item.AlertLevel == "Normal"
                ? Array.Empty<LeaveBalanceAlertItemDto>()
                : new[] { item };

            return new LeaveBalanceAlertsResponseDto
            {
                Thresholds = thresholds,
                Alerts = alerts
            };
        }

        public async Task<LeaveBalanceAlertsResponseDto> GetHrAlertsAsync(
            int requestingEmployeeId,
            string role,
            string? alertLevel = null,
            DateTime? asOfDate = null)
        {
            if (role is not ("HR" or "Board"))
                throw new UnauthorizedAccessException("Only HR or Board can view organization-wide balance alerts.");

            var allBalances = await _leaveBalanceService.GetAllLeaveBalancesAsync(asOfDate);
            var thresholds = GetThresholds();
            var nowUtc = DateTime.UtcNow;

            var items = allBalances
                .Select(b => EvaluateEmployee(b, thresholds, nowUtc))
                .Where(a => a.AlertLevel != "Normal")
                .Where(a => string.IsNullOrWhiteSpace(alertLevel) ||
                            string.Equals(a.AlertLevel, alertLevel.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.AlertLevel switch
                {
                    "Exhausted" => 1,
                    "Critical" => 2,
                    "Low" => 3,
                    _ => 4
                })
                .ThenBy(a => a.RemainingBalance)
                .ToList();

            return new LeaveBalanceAlertsResponseDto
            {
                Thresholds = thresholds,
                Alerts = items
            };
        }

        private static LeaveBalanceAlertItemDto EvaluateEmployee(
            LeaveBalanceDto balance,
            AlertThresholdsDto thresholds,
            DateTime nowUtc)
        {
            var remaining = balance.LeaveBalance;
            var newLevel = DetermineLevel(remaining, thresholds);

            var state = AlertStates.GetOrAdd(balance.EmployeeId, _ => new EmployeeAlertState
            {
                LastAlertLevel = "Normal",
                LastNotifiedBalance = remaining,
                LastNotifiedUtc = nowUtc
            });

            bool isDuplicate = false;

            if (newLevel == "Normal")
            {
                // Balance recovered above alert thresholds -> reset alert state so future drops notify again
                state.LastAlertLevel = "Normal";
                state.LastNotifiedBalance = remaining;
            }
            else
            {
                bool sameLevel = string.Equals(state.LastAlertLevel, newLevel, StringComparison.OrdinalIgnoreCase);
                bool balanceIncreasedSinceLastAlert = remaining > state.LastNotifiedBalance + 0.0001;

                if (sameLevel && !balanceIncreasedSinceLastAlert)
                {
                    // Same threshold condition already notified -> avoid spamming duplicate alerts
                    isDuplicate = true;
                }
                else
                {
                    // Either crossed into a worse/different alert level OR recovered above threshold and dropped again
                    state.LastAlertLevel = newLevel;
                    state.LastNotifiedBalance = remaining;
                    state.LastNotifiedUtc = nowUtc;
                }
            }

            return new LeaveBalanceAlertItemDto
            {
                EmployeeId = balance.EmployeeId,
                EmployeeCode = balance.EmployeeCode,
                EmployeeName = balance.EmployeeName,
                DepartmentName = balance.DepartmentName,
                LeaveTypeName = "Annual Leave",
                RemainingBalance = remaining,
                AlertLevel = newLevel,
                Message = BuildMessage(newLevel, remaining),
                EvaluatedAtUtc = nowUtc,
                IsDuplicateSuppressed = isDuplicate
            };
        }

        private static string DetermineLevel(double remaining, AlertThresholdsDto thresholds)
        {
            if (remaining <= thresholds.ExhaustedThreshold)
                return "Exhausted";
            if (remaining <= thresholds.CriticalThreshold)
                return "Critical";
            if (remaining <= thresholds.LowThreshold)
                return "Low";
            return "Normal";
        }

        private static string BuildMessage(string level, double remaining)
        {
            var formattedDays = remaining.ToString("0.#");
            return level switch
            {
                "Exhausted" => $"Your Annual Leave balance has been exhausted. Remaining Balance: {formattedDays} Days.",
                "Critical" => $"Your Annual Leave balance is at a critical level. Remaining Balance: {formattedDays} Days.",
                "Low" => $"Your Annual Leave balance is getting low. Remaining Balance: {formattedDays} Days.",
                _ => $"Your Annual Leave balance is normal. Remaining Balance: {formattedDays} Days."
            };
        }
    }
}