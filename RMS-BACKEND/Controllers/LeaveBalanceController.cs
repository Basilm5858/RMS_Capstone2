using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using RMS_BACKEND.DTOs;
using RMS_BACKEND.Services;
using RMS_BACKEND.Security;
using RMS_BACKEND.Repositories;

namespace RMS_BACKEND.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class LeaveBalanceController : ControllerBase
    {
        private readonly ILeaveBalanceService _leaveBalanceService;
        private readonly ILeaveBalanceAlertService _alertService;
        private readonly IEmployeeRepository _employees;

        public LeaveBalanceController(
            ILeaveBalanceService leaveBalanceService,
            ILeaveBalanceAlertService alertService,
            IEmployeeRepository employees)
        {
            _leaveBalanceService = leaveBalanceService;
            _alertService = alertService;
            _employees = employees;
        }

        [HttpGet("{employeeId}")]
        public async Task<ActionResult<LeaveBalanceDto>> GetLeaveBalance(
            int employeeId,
            [FromQuery] DateTime? asOfDate = null)
        {
            if (!User.IsOrganizationReader() && employeeId != User.EmployeeId())
            {
                var target = await _employees.GetByIdAsync(employeeId);
                if (!(User.IsInRole("Manager") && target?.ManagerId == User.EmployeeId()))
                    return Forbid();
            }
            try
            {
                var result = await _leaveBalanceService.GetLeaveBalanceAsync(employeeId, asOfDate);
                return Ok(result);
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }

        [HttpGet("my-balance")]
        public async Task<ActionResult<LeaveBalanceDto>> GetMyLeaveBalance(
            [FromQuery] DateTime? asOfDate = null)
        {
            try
            {
                var result = await _leaveBalanceService.GetLeaveBalanceAsync(User.EmployeeId(), asOfDate);
                return Ok(result);
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }

        [HttpGet("my-alerts")]
        public async Task<ActionResult<LeaveBalanceAlertsResponseDto>> GetMyBalanceAlerts(
            [FromQuery] DateTime? asOfDate = null)
        {
            try
            {
                var result = await _alertService.GetMyAlertsAsync(User.EmployeeId(), asOfDate);
                return Ok(result);
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }

        [HttpGet("alerts")]
        [Authorize(Roles = "HR,Board")]
        public async Task<ActionResult<LeaveBalanceAlertsResponseDto>> GetHrBalanceAlerts(
            [FromQuery] string? alertLevel = null,
            [FromQuery] DateTime? asOfDate = null)
        {
            try
            {
                var result = await _alertService.GetHrAlertsAsync(User.EmployeeId(), User.RmsRole(), alertLevel, asOfDate);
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

        [HttpGet("alert-thresholds")]
        [Authorize(Roles = "HR,Board")]
        public ActionResult<AlertThresholdsDto> GetAlertThresholds()
        {
            return Ok(_alertService.GetThresholds());
        }

        [HttpPut("alert-thresholds")]
        [Authorize(Roles = "HR,Board")]
        public ActionResult<AlertThresholdsDto> UpdateAlertThresholds([FromBody] AlertThresholdsDto thresholds)
        {
            try
            {
                return Ok(_alertService.UpdateThresholds(thresholds));
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }

        [HttpGet("team-balances")]
        [Authorize(Roles = "Manager")]
        public async Task<ActionResult<List<LeaveBalanceDto>>> GetTeamLeaveBalances(
            [FromQuery] DateTime? asOfDate = null)
        {
            try
            {
                var result = await _leaveBalanceService.GetLeaveBalancesForManagerAsync(User.EmployeeId(), asOfDate);
                return Ok(result);
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }

        [HttpGet("department/{departmentId}")]
        [Authorize(Roles = "HR,Board")]
        public async Task<ActionResult<List<LeaveBalanceDto>>> GetDepartmentLeaveBalances(
            int departmentId,
            [FromQuery] DateTime? asOfDate = null)
        {
            try
            {
                var result = await _leaveBalanceService.GetLeaveBalancesForDepartmentAsync(departmentId, asOfDate);
                return Ok(result);
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }

        [HttpGet("all")]
        [Authorize(Roles = "HR,Board")]
        public async Task<ActionResult<List<LeaveBalanceDto>>> GetAllLeaveBalances(
            [FromQuery] DateTime? asOfDate = null)
        {
            try
            {
                var result = await _leaveBalanceService.GetAllLeaveBalancesAsync(asOfDate);
                return Ok(result);
            }
            catch (Exception ex)
            {
                return ApiError.Map(this, ex);
            }
        }
    }
}