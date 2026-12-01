using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RMS_BACKEND.Data;
using RMS_BACKEND.Models;
using RMS_BACKEND.Security;

namespace RMS_BACKEND.Repositories
{
    public interface IEmployeeRepository
    {
        Task<Employee?> GetByIdAsync(int id);
        Task<Employee?> GetByCodeAsync(string code);
        Task<Employee?> AuthenticateAsync(string code, string password);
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
        private const string ExactBinaryCollation = "Latin1_General_BIN2";
        private readonly ApplicationDbContext _context;
        private readonly ILogger<EmployeeRepository> _logger;

        public EmployeeRepository(ApplicationDbContext context, ILogger<EmployeeRepository>? logger = null)
        {
            _context = context;
            _logger = logger ?? NullLogger<EmployeeRepository>.Instance;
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
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrEmpty(password)) return null;
            var employee = await _context.Employees
                .AsNoTracking()
                .Include(e => e.EmployeeLevel)
                .Include(e => e.Department)
                .Include(e => e.Manager)
                .FirstOrDefaultAsync(e => e.Code == code && !e.IsDeleted);
            if (employee is null) return null;

            var verification = PasswordProtector.VerifyDetailed(employee, password);
            if (!PasswordProtector.IsSuccess(verification))
                return null;

            if (!PasswordProtector.RequiresRehash(verification))
                return employee;

            var originalStoredPassword = employee.Password;
            var expectedByteLength = (long)originalStoredPassword.Length * sizeof(char);
            var upgradedHash = PasswordProtector.Hash(employee, password);

            int updatedRows;
            try
            {
                // Atomic conditional update: only upgrade if the active row still holds the exact verified value.
                // Binary collation + DATALENGTH prevents case-insensitive or trailing-space false matches.
                updatedRows = await _context.Employees
                    .Where(e => e.Id == employee.Id
                        && !e.IsDeleted
                        && EF.Functions.Collate(e.Password, ExactBinaryCollation) == originalStoredPassword
                        && EF.Functions.DataLength(e.Password) == expectedByteLength)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(e => e.Password, upgradedHash));
            }
            catch (Exception ex)
            {
                // Fail closed consistently with AuthController.Login's DB error policy without logging secrets.
                _logger.LogWarning(
                    "Password rehash persistence failed during authentication for employee {EmployeeId} ({ExceptionType}); stored credential was not upgraded.",
                    employee.Id,
                    ex.GetType().Name);
                throw;
            }

            if (updatedRows == 1)
            {
                employee.Password = upgradedHash;
                return employee;
            }

            // Concurrent password modification or soft-delete occurred: reload fresh value and re-verify without blindly retrying.
            var latestStoredPassword = await _context.Employees
                .AsNoTracking()
                .Where(e => e.Id == employee.Id && !e.IsDeleted)
                .Select(e => e.Password)
                .FirstOrDefaultAsync();

            if (string.IsNullOrEmpty(latestStoredPassword))
                return null;

            employee.Password = latestStoredPassword;
            return PasswordProtector.IsSuccess(PasswordProtector.VerifyDetailed(employee, password))
                ? employee
                : null;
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
