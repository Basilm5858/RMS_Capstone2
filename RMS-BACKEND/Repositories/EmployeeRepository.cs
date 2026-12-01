using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RMS_BACKEND.Data;
using RMS_BACKEND.Models;
using RMS_BACKEND.Security;

namespace RMS_BACKEND.Repositories
{
    public sealed record AuthenticatedEmployeeSession(Employee Employee, string Token);

    internal sealed record LockedEmployeeCredential(int Id, bool IsDeleted, string Password);

    public interface IEmployeeRepository
    {
        Task<Employee?> GetByIdAsync(int id);
        Task<Employee?> GetByCodeAsync(string code);
        Task<Employee?> AuthenticateAsync(string code, string password);
        Task<AuthenticatedEmployeeSession?> AuthenticateAndIssueSessionAsync(string code, string password, SessionService sessions);
        Task<List<Employee>> GetAllAsync();
        Task<List<Employee>> GetByDepartmentAsync(int departmentId);
        Task<List<Employee>> GetSubordinatesAsync(int managerId);
        Task<Employee> CreateAsync(Employee employee);
        Task<Employee> UpdateAsync(Employee employee);
        Task<bool> DeleteAsync(int id);
        Task<bool> ExistsAsync(int id);
        Task<bool> CodeExistsAsync(string code);
        Task<int> GetNextIdAsync();
    }

    public class EmployeeRepository : IEmployeeRepository
    {
        public const string ExactBinaryCollation = "Latin1_General_BIN2";
        private readonly ApplicationDbContext _context;
        private readonly ILogger<EmployeeRepository> _logger;

        public EmployeeRepository(ApplicationDbContext context, ILogger<EmployeeRepository>? logger = null)
        {
            _context = context;
            _logger = logger ?? NullLogger<EmployeeRepository>.Instance;
        }

        /// <summary>
        /// Acquires a SQL Server UPDLOCK, HOLDLOCK row lock on dbo.Employees for the specified PK
        /// within the active transaction and returns the committed active/password state.
        /// Both Login and ChangePassword must acquire this lock before mutating password or AuthSessions rows.
        /// </summary>
        internal static async Task<LockedEmployeeCredential?> LockEmployeeCredentialRowAsync(
            ApplicationDbContext db,
            int employeeId)
        {
            if (db.Database.CurrentTransaction is null)
                throw new InvalidOperationException("Employee credential locking requires an active database transaction.");

            var rows = await db.Database
                .SqlQuery<LockedEmployeeCredential>(
                    $"""
                    SELECT TOP (1) [Id], [IsDeleted], [Password]
                    FROM [dbo].[Employees] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [Id] = {employeeId}
                    """)
                .ToListAsync();
            return rows.FirstOrDefault();
        }

        public static Task<int> ExecuteConditionalPasswordUpdateAsync(
            ApplicationDbContext db,
            int employeeId,
            string expectedStoredPassword,
            string replacementHash)
        {
            var expectedByteLength = (long)expectedStoredPassword.Length * sizeof(char);
            return db.Employees
                .Where(e => e.Id == employeeId
                    && !e.IsDeleted
                    && EF.Functions.Collate(e.Password, ExactBinaryCollation) == expectedStoredPassword
                    && EF.Functions.DataLength(e.Password) == expectedByteLength)
                .ExecuteUpdateAsync(setters => setters.SetProperty(e => e.Password, replacementHash));
        }

        public async Task<Employee?> GetByIdAsync(int id)
        {
            return await _context.Employees
                .Include(e => e.EmployeeLevel)
                .Include(e => e.Department)
                .Include(e => e.Manager)
                .FirstOrDefaultAsync(e => e.Id == id);
        }

        public async Task<Employee?> GetByCodeAsync(string code)
        {
            return await _context.Employees
                .Include(e => e.EmployeeLevel)
                .Include(e => e.Department)
                .Include(e => e.Manager)
                .FirstOrDefaultAsync(e => e.Code == code);
        }

        public async Task<Employee?> AuthenticateAsync(string code, string password)
        {
            var result = await AuthenticateCoreAsync(code, password, sessions: null);
            return result?.Employee;
        }

        public Task<AuthenticatedEmployeeSession?> AuthenticateAndIssueSessionAsync(
            string code,
            string password,
            SessionService sessions)
        {
            ArgumentNullException.ThrowIfNull(sessions);
            if (!ReferenceEquals(_context, sessions.Context))
                throw new InvalidOperationException("SessionService must share the scoped ApplicationDbContext for atomic login coordination.");

            return AuthenticateCoreAsync(code, password, sessions);
        }

        private async Task<AuthenticatedEmployeeSession?> AuthenticateCoreAsync(
            string code,
            string password,
            SessionService? sessions)
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrEmpty(password)) return null;

            // Pre-check outside any transaction/lock so invalid credentials never hold row locks.
            var employee = await _context.Employees
                .AsNoTracking()
                .Include(e => e.EmployeeLevel)
                .Include(e => e.Department)
                .Include(e => e.Manager)
                .FirstOrDefaultAsync(e => e.Code == code && !e.IsDeleted);
            if (employee is null) return null;

            var initialVerification = PasswordProtector.VerifyDetailed(employee, password);
            if (!PasswordProtector.IsSuccess(initialVerification))
                return null;

            // Fast return for direct repository-only callers (no session issuance) when no rehash is needed.
            if (sessions is null && !PasswordProtector.RequiresRehash(initialVerification))
                return new AuthenticatedEmployeeSession(employee, string.Empty);

            var initialStoredPassword = employee.Password;
            var requiresRehash = PasswordProtector.RequiresRehash(initialVerification);
            var upgradedHash = requiresRehash ? PasswordProtector.Hash(employee, password) : null;

            var ownsTransaction = _context.Database.CurrentTransaction is null;
            var transaction = ownsTransaction ? await _context.Database.BeginTransactionAsync() : null;
            try
            {
                // Acquire employee-row UPDLOCK, HOLDLOCK first (same lock order as ChangePassword: Employees -> AuthSessions).
                var locked = await LockEmployeeCredentialRowAsync(_context, employee.Id);
                if (locked is null || locked.IsDeleted || string.IsNullOrEmpty(locked.Password))
                {
                    if (transaction is not null) await transaction.RollbackAsync();
                    return null;
                }

                if (string.Equals(locked.Password, initialStoredPassword, StringComparison.Ordinal))
                {
                    if (requiresRehash)
                    {
                        var updatedRows = await ExecuteConditionalPasswordUpdateAsync(
                            _context,
                            employee.Id,
                            initialStoredPassword,
                            upgradedHash!);

                        if (updatedRows == 1)
                        {
                            employee.Password = upgradedHash!;
                        }
                        else
                        {
                            // Defensive fallback if an external non-locking writer mutated the row.
                            var latestStoredPassword = await _context.Employees
                                .AsNoTracking()
                                .Where(e => e.Id == employee.Id && !e.IsDeleted)
                                .Select(e => e.Password)
                                .FirstOrDefaultAsync();
                            if (string.IsNullOrEmpty(latestStoredPassword))
                            {
                                if (transaction is not null) await transaction.RollbackAsync();
                                return null;
                            }

                            employee.Password = latestStoredPassword;
                            if (!PasswordProtector.IsSuccess(PasswordProtector.VerifyDetailed(employee, password)))
                            {
                                if (transaction is not null) await transaction.RollbackAsync();
                                return null;
                            }
                        }
                    }
                }
                else
                {
                    // Password changed before lock acquisition: re-verify against committed locked value without overwriting.
                    employee.Password = locked.Password;
                    if (!PasswordProtector.IsSuccess(PasswordProtector.VerifyDetailed(employee, password)))
                    {
                        if (transaction is not null) await transaction.RollbackAsync();
                        return null;
                    }
                }

                var token = sessions is not null
                    ? await sessions.IssueAsync(employee.Id)
                    : string.Empty;

                if (transaction is not null)
                    await transaction.CommitAsync();

                return new AuthenticatedEmployeeSession(employee, token);
            }
            catch (Exception ex)
            {
                // Fail closed without logging passwords, hashes, tokens, or connection strings.
                _logger.LogWarning(
                    "Coordinated authentication persistence failed for employee {EmployeeId} ({ExceptionType}); stored credential and session state were not committed.",
                    employee.Id,
                    ex.GetType().Name);
                throw;
            }
            finally
            {
                if (transaction is not null)
                    await transaction.DisposeAsync();
            }
        }

        public async Task<List<Employee>> GetAllAsync()
        {
            return await _context.Employees
                .Include(e => e.EmployeeLevel)
                .Include(e => e.Department)
                .Include(e => e.Manager)
                .ToListAsync();
        }

        public async Task<List<Employee>> GetByDepartmentAsync(int departmentId)
        {
            return await _context.Employees
                .Include(e => e.EmployeeLevel)
                .Include(e => e.Department)
                .Include(e => e.Manager)
                .Where(e => e.DepartmentID == departmentId)
                .ToListAsync();
        }

        public async Task<List<Employee>> GetSubordinatesAsync(int managerId)
        {
            return await _context.Employees
                .Include(e => e.EmployeeLevel)
                .Include(e => e.Department)
                .Where(e => e.ManagerId == managerId)
                .ToListAsync();
        }

        public async Task<Employee> CreateAsync(Employee employee)
        {
            _context.Employees.Add(employee);
            await _context.SaveChangesAsync();
            return employee;
        }

        public async Task<Employee> UpdateAsync(Employee employee)
        {
            _context.Employees.Update(employee);
            await _context.SaveChangesAsync();
            return employee;
        }

        public async Task<bool> DeleteAsync(int id)
        {
            var employee = await _context.Employees.FindAsync(id);
            if (employee == null || employee.IsDeleted)
                return false;

            employee.IsDeleted = true;
            await _context.SaveChangesAsync();
            return true;
        }

        public async Task<bool> ExistsAsync(int id)
        {
            return await _context.Employees.AnyAsync(e => e.Id == id);
        }

        public async Task<bool> CodeExistsAsync(string code)
        {
            return await _context.Employees.AnyAsync(e => e.Code == code);
        }

        public Task<int> GetNextIdAsync() => SequenceIdAllocator.NextEmployeeIdAsync(_context);
    }
}
