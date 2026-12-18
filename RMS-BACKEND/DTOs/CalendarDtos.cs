namespace RMS_BACKEND.DTOs
{
    public sealed class LeaveCalendarItemDto
    {
        public int TransactionId { get; set; }
        public int EmployeeId { get; set; }
        public string EmployeeName { get; set; } = string.Empty;
        public string EmployeeCode { get; set; } = string.Empty;
        public int DepartmentId { get; set; }
        public string DepartmentName { get; set; } = string.Empty;
        public int TransactionTypeId { get; set; }
        public string LeaveTypeName { get; set; } = string.Empty;
        public string LeaveTypeColor { get; set; } = "#2563EB";
        public int StatusId { get; set; }
        public string StatusName { get; set; } = string.Empty;
        public DateTime StartDate { get; set; }
        public DateTime EndDate { get; set; }
        public double TotalDays { get; set; }
        public string Scope { get; set; } = "Personal";
    }

    public sealed class LeaveTypeLegendItemDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string ColorHex { get; set; } = "#2563EB";
    }

    public sealed class LeaveCalendarResponseDto
    {
        public string Scope { get; set; } = "Personal";
        public DateTime RangeStart { get; set; }
        public DateTime RangeEnd { get; set; }
        public IReadOnlyList<LeaveTypeLegendItemDto> Legend { get; set; } = Array.Empty<LeaveTypeLegendItemDto>();
        public IReadOnlyList<LeaveCalendarItemDto> Items { get; set; } = Array.Empty<LeaveCalendarItemDto>();
    }
}