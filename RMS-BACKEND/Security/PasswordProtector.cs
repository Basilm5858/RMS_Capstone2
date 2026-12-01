using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using RMS_BACKEND.Models;

namespace RMS_BACKEND.Security;

/// <summary>Distinguishes modern Identity hashes, upgradeable hashes, legacy plaintext credentials, and failures.</summary>
public enum PasswordVerificationStatus
{
    Failed = 0,
    Success = 1,
    SuccessRehashNeeded = 2,
    SuccessLegacyPlaintext = 3
}

/// <summary>Hashes new credentials and verifies Identity hashes and legacy plaintext rows.</summary>
public static class PasswordProtector
{
    /// <summary>Matches the SQL Server nvarchar(200) / MaxLength(200) column limit on dbo.Employees.Password.</summary>
    public const int MaxStoredPasswordLength = 200;

    /// <summary>Base64 prefix of ASP.NET Core Identity v3 PBKDF2 password hashes.</summary>
    public const string IdentityV3HashPrefix = "AQAAAA";

    /// <summary>Base64 length of an ASP.NET Core Identity v2 hash (49 decoded bytes: 1 marker + 16 salt + 32 subkey).</summary>
    private const int IdentityV2Base64Length = 68;
    private const int IdentityV2DecodedByteLength = 49;

    private static readonly PasswordHasherOptions HasherOptions = new()
    {
        CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3
    };

    /// <summary>Active PBKDF2 iteration count configured for ASP.NET Core Identity v3 hashes.</summary>
    public static int ActiveIterationCount => HasherOptions.IterationCount;

    private static readonly PasswordHasher<Employee> Hasher = new(Options.Create(HasherOptions));

    private static readonly string[] UnsupportedEncodedHashPrefixes =
    [
        "$2a$", "$2b$", "$2y$", "$2x$",
        "$argon2id$", "$argon2i$", "$argon2d$",
        "$scrypt$", "$7$", "$pbkdf2-",
        "$1$", "$5$", "$6$", "$y$", "$apr1$",
        "pbkdf2_sha256$", "pbkdf2_sha512$", "pbkdf2_sha1$",
        "scrypt$", "argon2$", "bcrypt$", "bcrypt_sha256$",
        "{sha}", "{ssha}", "{sha256}", "{ssha256}", "{sha512}", "{ssha512}",
        "{md5}", "{smd5}", "{bcrypt}", "{pbkdf2}", "{argon2}", "{crypt}",
        "sha256:", "sha512:", "sha1:", "md5:", "bcrypt:", "argon2:", "pbkdf2:", "scrypt:"
    ];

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

    public static bool IsSuccess(PasswordVerificationStatus status) =>
        status is PasswordVerificationStatus.Success
            or PasswordVerificationStatus.SuccessRehashNeeded
            or PasswordVerificationStatus.SuccessLegacyPlaintext;

    public static bool RequiresRehash(PasswordVerificationStatus status) =>
        status is PasswordVerificationStatus.SuccessRehashNeeded
            or PasswordVerificationStatus.SuccessLegacyPlaintext;

    public static PasswordVerificationStatus VerifyDetailed(Employee employee, string password)
    {
        if (employee is null || string.IsNullOrEmpty(employee.Password) || string.IsNullOrEmpty(password))
            return PasswordVerificationStatus.Failed;

        var stored = employee.Password;

        if (stored.StartsWith(IdentityV3HashPrefix, StringComparison.Ordinal) || IsIdentityV2HashFormat(stored))
        {
            try
            {
                return Hasher.VerifyHashedPassword(employee, stored, password) switch
                {
                    PasswordVerificationResult.Success => PasswordVerificationStatus.Success,
                    PasswordVerificationResult.SuccessRehashNeeded => PasswordVerificationStatus.SuccessRehashNeeded,
                    _ => PasswordVerificationStatus.Failed
                };
            }
            catch (FormatException)
            {
                return PasswordVerificationStatus.Failed;
            }
        }

        // Never fall back to plaintext acceptance for malformed Identity markers or unknown encoded hash formats.
        if (IsUnsupportedEncodedHashFormat(stored))
            return PasswordVerificationStatus.Failed;

        // Legacy plaintext compatibility (constant-time ordinal comparison over exact UTF-16 code units).
        return CryptographicOperations.FixedTimeEquals(
            MemoryMarshal.AsBytes(stored.AsSpan()),
            MemoryMarshal.AsBytes(password.AsSpan()))
            ? PasswordVerificationStatus.SuccessLegacyPlaintext
            : PasswordVerificationStatus.Failed;
    }

    public static bool Verify(Employee employee, string password) =>
        IsSuccess(VerifyDetailed(employee, password));

    public static bool IsUnsupportedEncodedHashFormat(string? storedPassword)
    {
        if (string.IsNullOrEmpty(storedPassword))
            return false;

        foreach (var prefix in UnsupportedEncodedHashPrefixes)
        {
            if (storedPassword.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Reject other Identity-like versioned Base64 markers (e.g., corrupted AQAA* or future AgAAAA* headers).
        if (storedPassword.StartsWith("AQAA", StringComparison.Ordinal) &&
            !storedPassword.StartsWith(IdentityV3HashPrefix, StringComparison.Ordinal))
            return true;

        if (storedPassword.StartsWith("AgAAAA", StringComparison.Ordinal))
            return true;

        return false;
    }

    private static bool IsIdentityV2HashFormat(string storedPassword)
    {
        // Byte 0 == 0x00 encodes the first 6 bits as 'A' and bits 6..7 as 00 ('A'..'P' in char 1).
        if (storedPassword.Length != IdentityV2Base64Length ||
            storedPassword[0] != 'A' ||
            storedPassword[1] is < 'A' or > 'P')
            return false;

        Span<byte> decoded = stackalloc byte[IdentityV2DecodedByteLength];
        return Convert.TryFromBase64String(storedPassword, decoded, out var bytesWritten)
            && bytesWritten == IdentityV2DecodedByteLength
            && decoded[0] == 0x00;
    }
}
