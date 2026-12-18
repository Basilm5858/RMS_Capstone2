using Microsoft.AspNetCore.Mvc;
using RMS_BACKEND.DTOs;
using RMS_BACKEND.Services;
using RMS_BACKEND.Security;

namespace RMS_BACKEND.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class DashboardController : ControllerBase
    {
        private readonly IDashboardService _dashboardService;
        private readonly ILeaveCalendarService _calendarService;

        public DashboardController(
            IDashboardService dashboardService,
            ILeaveCalendarService calendarService)
        {
            _dashboardService = dashboardService;
            _calendarService = calendarService;
        }

        /// <summary>
        /// Get dashboard statistics with filters
        /// </summary>
        [HttpPost("stats")]
        public async Task<ActionResult<DashboardStatsDto>> GetDashboardStats(
            [FromBody] DashboardFilterDto filter)
        {
            try
            {
                var result = await _dashboardService.GetDashboardStatsAsync(filter, User.EmployeeId(), User.RmsRole());
                return Ok(result);
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }

        /// <summary>
        /// Get chart data (bar and pie charts) with filters
        /// </summary>
        [HttpPost("charts")]
        public async Task<ActionResult<ChartDataDto>> GetChartData(
            [FromBody] DashboardFilterDto filter)
        {
            try
            {
                var result = await _dashboardService.GetChartDataAsync(filter, User.EmployeeId(), User.RmsRole());
                return Ok(result);
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }

        /// <summary>
        /// Get role-scoped leave calendar items and leave type legend
        /// </summary>
        [HttpGet("calendar")]
        public async Task<ActionResult<LeaveCalendarResponseDto>> GetLeaveCalendar(
            [FromQuery] DateTime? startDate = null,
            [FromQuery] DateTime? endDate = null,
            [FromQuery] int? employeeId = null,
            [FromQuery] int? departmentId = null,
            [FromQuery] int? transactionTypeId = null,
            [FromQuery] int? statusId = null,
            [FromQuery] bool includeCancelledOrRejected = false)
        {
            try
            {
                var result = await _calendarService.GetCalendarAsync(
                    User.EmployeeId(),
                    User.RmsRole(),
                    startDate,
                    endDate,
                    employeeId,
                    departmentId,
                    transactionTypeId,
                    statusId,
                    includeCancelledOrRejected);

                return Ok(result);
            }
            catch (UnauthorizedAccessException)
            {
                return Forbid();
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }
    }
}