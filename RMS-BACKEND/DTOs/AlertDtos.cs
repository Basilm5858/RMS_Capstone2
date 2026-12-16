namespace RMS_BACKEND.DTOs
{
    public sealed class AlertThresholdsDto
    {
        public double LowThreshold { get; set; } = 5.0;
        public double CriticalThreshold { get; set; } = 2.0;
        public double ExhaustedThreshold { get; set; } = 0.0;
    }

    public sealed class LeaveBalanceAlertItemDto
    {
        public int EmployeeId { get; set; }
        public string EmployeeCode { get; set; } = string.Empty;
        public string EmployeeName { get; set; } = string.Empty;
        public string DepartmentName { get; set; } = string.Empty;
        public string LeaveTypeName { get; set; } = "Annual Leave";
        public double RemainingBalance { get; set; }
        public string AlertLevel { get; set; } = "Normal"; // Normal | Low | Critical | Exhausted
        public string Message { get; set; } = string.Empty;
        public DateTime EvaluatedAtUtc { get; set; }
        public bool IsDuplicateSuppressed { get; set; }
    }

    public sealed class LeaveBalanceAlertsResponseDto
    {
        public AlertThresholdsDto Thresholds { get; set; } = new();
        public IReadOnlyList<LeaveBalanceAlertItemDto> Alerts { get; set; } = Array.Empty<LeaveBalanceAlertItemDto>();
    }
}