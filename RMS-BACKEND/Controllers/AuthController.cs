using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using RMS_BACKEND.Data;
using RMS_BACKEND.DTOs;
using RMS_BACKEND.Repositories;
using RMS_BACKEND.Services;
using RMS_BACKEND.Security;

namespace RMS_BACKEND.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private readonly IEmployeeRepository _employeeRepo;
        private readonly IRequestStateMachineService _stateMachine;
        private readonly SessionService _sessions;
        private readonly ApplicationDbContext _db;
        private readonly LoginAttemptGuard _loginGuard;

        public AuthController(
            IEmployeeRepository employeeRepo,
            IRequestStateMachineService stateMachine,
            SessionService sessions,
            ApplicationDbContext db,
            LoginAttemptGuard loginGuard)
        {
            _employeeRepo = employeeRepo;
            _stateMachine = stateMachine;
            _sessions = sessions;
            _db = db;
            _loginGuard = loginGuard;
        }

        [HttpPost("login")]
        [AllowAnonymous]
        [EnableRateLimiting("login")]
        public async Task<ActionResult<LoginResponseDto>> Login([FromBody] LoginRequestDto request)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(request.Code) || request.Code.Length > 50 ||
                    string.IsNullOrEmpty(request.Password))
                    return Unauthorized(new { message = "Invalid credentials" });
                if (!await _loginGuard.TryAcquireAsync(request.Code))
                    return StatusCode(429, new { message = "Too many login attempts; try again later" });
                var authenticated = await _employeeRepo.AuthenticateAndIssueSessionAsync(
                    request.Code, request.Password, _sessions);

                if (authenticated == null)
                    return Unauthorized(new { message = "Invalid credentials" });

                await _loginGuard.ClearAsync(request.Code);

                var employee = authenticated.Employee;
                var isManager = employee.EmployeeRole == Models.EmployeeRole.Manager;
                var role = _stateMachine.DetermineUserRole(employee.DepartmentID, isManager);

                var response = new LoginResponseDto
                {
                    Id = employee.Id,
                    Code = employee.Code,
                    Name = employee.Name,
                    DepartmentID = employee.DepartmentID,
                    DepartmentName = employee.Department?.StatusName ?? "",
                    Role = role,
                    IsManager = isManager,
                    ManagerId = employee.ManagerId,
                    Token = authenticated.Token
                };

                return Ok(response);
            }
            catch (Exception)
            {
                return StatusCode(500, new { message = "Login failed" });
            }
        }

        [HttpPost("logout")]
        public async Task<IActionResult> Logout()
        {
            if (Guid.TryParse(User.FindFirstValue("session_id"), out var sessionId))
                await _sessions.RevokeAsync(sessionId);
            return NoContent();
        }

        [HttpGet("me")]
        public async Task<ActionResult<LoginResponseDto>> Me()
        {
            var employee = await _employeeRepo.GetByIdAsync(User.EmployeeId());
            if (employee is null || employee.IsDeleted) return Unauthorized();
            var isManager = employee.EmployeeRole == Models.EmployeeRole.Manager;
            return Ok(new LoginResponseDto
            {
                Id = employee.Id,
                Code = employee.Code,
                Name = employee.Name,
                DepartmentID = employee.DepartmentID,
                DepartmentName = employee.Department?.StatusName ?? "",
                Role = _stateMachine.DetermineUserRole(employee.DepartmentID, isManager),
                IsManager = isManager,
                ManagerId = employee.ManagerId
            });
        }

        public static string? TryApplyPasswordChange(Models.Employee employee, string? currentPassword, string? newPassword)
        {
            if (string.IsNullOrWhiteSpace(currentPassword) ||
                string.IsNullOrWhiteSpace(newPassword) ||
                newPassword.Length < 9 || newPassword.Length > 128)
                return "New password must be 9–128 characters";

            if (!PasswordProtector.Verify(employee, currentPassword))
                return "Current password is incorrect";

            if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
                return "New password must be different";

            employee.Password = PasswordProtector.Hash(employee, newPassword);
            return null;
        }

        [HttpPost("change-password")]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequestDto request)
        {
            if (string.IsNullOrWhiteSpace(request.CurrentPassword) ||
                string.IsNullOrWhiteSpace(request.NewPassword) ||
                request.NewPassword.Length < 9 || request.NewPassword.Length > 128)
                return BadRequest(new { message = "New password must be 9–128 characters" });

            var employeeId = User.EmployeeId();
            var preRead = await _db.Employees.AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == employeeId && !e.IsDeleted);
            if (preRead is null) return Unauthorized();

            var preReadPassword = preRead.Password;
            var changeError = TryApplyPasswordChange(preRead, request.CurrentPassword, request.NewPassword);
            if (changeError is not null)
                return BadRequest(new { message = changeError });

            var newPasswordHash = preRead.Password;

            // Coordinate with Login using the exact same employee-row UPDLOCK, HOLDLOCK and lock order (Employees -> AuthSessions).
            await using var transaction = await _db.Database.BeginTransactionAsync();
            var locked = await EmployeeRepository.LockEmployeeCredentialRowAsync(_db, employeeId);
            if (locked is null || locked.IsDeleted)
            {
                await transaction.RollbackAsync();
                return Unauthorized();
            }

            if (!string.Equals(locked.Password, preReadPassword, StringComparison.Ordinal))
            {
                var lockedCandidate = new Models.Employee { Id = locked.Id, Password = locked.Password };
                var lockedError = TryApplyPasswordChange(lockedCandidate, request.CurrentPassword, request.NewPassword);
                if (lockedError is not null)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new { message = lockedError });
                }

                newPasswordHash = lockedCandidate.Password;
            }

            var updatedRows = await EmployeeRepository.ExecuteConditionalPasswordUpdateAsync(
                _db,
                employeeId,
                locked.Password,
                newPasswordHash);
            if (updatedRows != 1)
            {
                await transaction.RollbackAsync();
                return StatusCode(409, new { message = "Password state changed concurrently; please retry" });
            }

            var now = DateTime.UtcNow;
            await _db.AuthSessions.Where(s => s.EmployeeId == employeeId && s.RevokedUtc == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedUtc, now));
            await transaction.CommitAsync();
            return NoContent();
        }
    }
}
