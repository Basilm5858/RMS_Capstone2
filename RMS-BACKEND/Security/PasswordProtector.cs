using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using RMS_BACKEND.Models;

namespace RMS_BACKEND.Security;

/// <summary>Hashes new credentials and verifies both hashed credentials and legacy plaintext rows.</summary>
public static class PasswordProtector
{
    /// <summary>Matches the SQL Server nvarchar(200) / MaxLength(200) column limit on dbo.Employees.Password.</summary>
    public const int MaxStoredPasswordLength = 200;

    /// <summary>Base64 prefix of ASP.NET Core Identity v3 PBKDF2-HMAC-SHA512 password hashes.</summary>
    public const string IdentityV3HashPrefix = "AQAAAA";

    private static readonly PasswordHasher<Employee> Hasher = new();

    public static string Hash(Employee employee, string password)
    {
        ArgumentNullException.ThrowIfNull(employee);
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Password cannot be empty.", nameof(password));

        var hash = Hasher.HashPassword(employee, password);
        if (string.IsNullOrWhiteSpace(hash) ||
            !hash.StartsWith(IdentityV3HashPrefix, StringComparison.Ordinal) ||
            string.Equals(hash, password, StringComparison.Ordinal) ||
            hash.Length > MaxStoredPasswordLength)
        {
            throw new InvalidOperationException("Generated password hash failed format or storage-length validation.");
        }

        return hash;
    }

    public static bool Verify(Employee employee, string password)
    {
        if (employee is null || string.IsNullOrEmpty(employee.Password) || string.IsNullOrEmpty(password))
            return false;

        if (employee.Password.StartsWith(IdentityV3HashPrefix, StringComparison.Ordinal))
        {
            try
            {
                return Hasher.VerifyHashedPassword(employee, employee.Password, password) is
                    PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        // Legacy plaintext compatibility (constant-time ordinal comparison over exact UTF-16 code units).
        // Never fall back to plaintext when a stored value carries the Identity v3 hash prefix.
        return CryptographicOperations.FixedTimeEquals(
            MemoryMarshal.AsBytes(employee.Password.AsSpan()),
            MemoryMarshal.AsBytes(password.AsSpan()));
    }
}
