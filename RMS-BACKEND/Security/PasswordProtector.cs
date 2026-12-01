using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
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

    private static readonly string[] BcryptPrefixes = ["$2a$", "$2b$", "$2y$", "$2x$"];
    private static readonly string[] Argon2Prefixes = ["$argon2id$", "$argon2i$", "$argon2d$"];
    private static readonly string[] UnixCryptPrefixes = ["$1$", "$5$", "$6$", "$y$", "$apr1$"];
    private static readonly string[] DjangoHashPrefixes =
    [
        "pbkdf2_sha256$", "pbkdf2_sha512$", "pbkdf2_sha1$",
        "scrypt$", "argon2$", "bcrypt$", "bcrypt_sha256$"
    ];
    private static readonly string[] LdapHashPrefixes =
    [
        "{sha}", "{ssha}", "{sha256}", "{ssha256}", "{sha512}", "{ssha512}",
        "{md5}", "{smd5}", "{bcrypt}", "{pbkdf2}", "{argon2}", "{crypt}"
    ];
    private static readonly string[] ColonHexDigestPrefixes = ["sha256:", "sha512:", "sha1:", "md5:"];
    private static readonly string[] ColonKdfPrefixes = ["bcrypt:", "argon2:", "pbkdf2:", "scrypt:"];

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

        // Unconditional fail-closed routing for Identity v3 (AQAAAA*) and valid Identity v2 hashes.
        var isIdentityV3 = stored.StartsWith(IdentityV3HashPrefix, StringComparison.Ordinal);
        if (isIdentityV3 || IsValidIdentityV2Hash(stored))
        {
            try
            {
                var result = Hasher.VerifyHashedPassword(employee, stored, password);
                return result switch
                {
                    PasswordVerificationResult.Success => isIdentityV3 && IdentityV3UsesLegacyPrf(stored)
                        ? PasswordVerificationStatus.SuccessRehashNeeded
                        : PasswordVerificationStatus.Success,
                    PasswordVerificationResult.SuccessRehashNeeded => PasswordVerificationStatus.SuccessRehashNeeded,
                    _ => PasswordVerificationStatus.Failed
                };
            }
            catch (FormatException)
            {
                return PasswordVerificationStatus.Failed;
            }
        }

        // Never fall back to plaintext acceptance for detectably malformed Identity v2 or unsupported encoded formats.
        if (IsMalformedIdentityV2Candidate(stored) || IsUnsupportedEncodedHashFormat(stored))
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

    /// <summary>
    /// Structurally detects common unsupported encoded password hash formats without rejecting
    /// ordinary short or free-form legacy plaintext passwords that merely share a brief prefix.
    /// </summary>
    public static bool IsUnsupportedEncodedHashFormat(string? storedPassword)
    {
        if (string.IsNullOrEmpty(storedPassword))
            return false;

        // Bcrypt: $2a$/$2b$/$2y$/$2x$ + 2-digit cost + '$' + payload (no whitespace).
        foreach (var prefix in BcryptPrefixes)
        {
            if (storedPassword.StartsWith(prefix, StringComparison.Ordinal)
                && storedPassword.Length >= 20
                && !ContainsWhitespace(storedPassword)
                && char.IsAsciiDigit(storedPassword[4])
                && char.IsAsciiDigit(storedPassword[5])
                && storedPassword[6] == '$')
                return true;
        }

        // Argon2 PHC: $argon2(id|i|d)$ + additional '$' segments (no whitespace).
        foreach (var prefix in Argon2Prefixes)
        {
            if (storedPassword.StartsWith(prefix, StringComparison.Ordinal)
                && storedPassword.Length >= 24
                && !ContainsWhitespace(storedPassword)
                && CountChar(storedPassword, '$') >= 3)
                return true;
        }

        // scrypt PHC ($scrypt$params$salt$hash) and crypt-style $7$ (requires 3rd '$' and encoded body).
        if (storedPassword.StartsWith("$scrypt$", StringComparison.Ordinal)
            && storedPassword.Length >= 24
            && !ContainsWhitespace(storedPassword)
            && CountChar(storedPassword, '$') >= 3)
            return true;

        if (storedPassword.StartsWith("$7$", StringComparison.Ordinal)
            && storedPassword.Length >= 32
            && !ContainsWhitespace(storedPassword)
            && CountChar(storedPassword, '$') >= 3)
            return true;

        // PHC PBKDF2 ($pbkdf2-sha256$rounds$salt$hash).
        if (storedPassword.StartsWith("$pbkdf2-", StringComparison.Ordinal)
            && storedPassword.Length >= 24
            && !ContainsWhitespace(storedPassword)
            && CountChar(storedPassword, '$') >= 3)
            return true;

        // Unix / Apache crypt ($1$, $5$, $6$, $y$, $apr1$): case-sensitive ID + >=3 '$' + no whitespace.
        foreach (var prefix in UnixCryptPrefixes)
        {
            if (storedPassword.StartsWith(prefix, StringComparison.Ordinal)
                && storedPassword.Length >= 24
                && !ContainsWhitespace(storedPassword)
                && CountChar(storedPassword, '$') >= 3)
                return true;
        }

        // Django / Passlib prefixed hashes (e.g., pbkdf2_sha256$260000$salt$hash).
        foreach (var prefix in DjangoHashPrefixes)
        {
            if (storedPassword.StartsWith(prefix, StringComparison.Ordinal)
                && storedPassword.Length >= 24
                && !ContainsWhitespace(storedPassword)
                && CountChar(storedPassword, '$') >= 3)
                return true;
        }

        // LDAP / RFC 2307 prefixed hashes ({SSHA}..., {SHA256}...): case-insensitive tag + >=16-char encoded payload.
        foreach (var prefix in LdapHashPrefixes)
        {
            if (storedPassword.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var payload = storedPassword.AsSpan(prefix.Length);
                if (payload.Length >= 16 && IsEncodedPayload(payload))
                    return true;
            }
        }

        // Colon-prefixed hex digests (md5:, sha1:, sha256:, sha512:): case-insensitive tag + >=32-char hex/base64 payload.
        foreach (var prefix in ColonHexDigestPrefixes)
        {
            if (storedPassword.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var payload = storedPassword.AsSpan(prefix.Length);
                if (payload.Length >= 32 && IsHexOrBase64Payload(payload))
                    return true;
            }
        }

        // Colon-prefixed KDF encodings (bcrypt:, argon2:, pbkdf2:, scrypt:): case-insensitive tag + >=24-char encoded payload.
        foreach (var prefix in ColonKdfPrefixes)
        {
            if (storedPassword.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var payload = storedPassword.AsSpan(prefix.Length);
                if (payload.Length >= 24 && IsEncodedPayload(payload))
                    return true;
            }
        }

        // Other Base64 Identity-like versioned markers (e.g., non-standard AQAA* PRF or future AgAAAA* header).
        if (!storedPassword.StartsWith(IdentityV3HashPrefix, StringComparison.Ordinal)
            && (storedPassword.StartsWith("AQAA", StringComparison.Ordinal)
                || storedPassword.StartsWith("AgAAAA", StringComparison.Ordinal))
            && storedPassword.Length >= 24
            && IsValidBase64String(storedPassword))
            return true;

        return false;
    }

    private static bool IsValidIdentityV2Hash(string storedPassword)
    {
        // Byte 0 == 0x00 encodes the first 6 bits as 'A' and bits 6..7 as 00 ('A'..'P' in char 1).
        if (storedPassword.Length != IdentityV2Base64Length
            || storedPassword[0] != 'A'
            || storedPassword[1] is < 'A' or > 'P')
            return false;

        Span<byte> decoded = stackalloc byte[IdentityV2DecodedByteLength];
        return Convert.TryFromBase64String(storedPassword, decoded, out var bytesWritten)
            && bytesWritten == IdentityV2DecodedByteLength
            && decoded[0] == 0x00;
    }

    /// <summary>
    /// Detects corrupted or truncated Identity v2 hash candidates (A[A-P] Base64-like payloads with
    /// explicit Base64 structural markers such as trailing '==' or '+'/'/'/'=') while avoiding false
    /// positives on ordinary alphanumeric legacy plaintext passwords.
    /// </summary>
    public static bool IsMalformedIdentityV2Candidate(string? storedPassword)
    {
        if (string.IsNullOrEmpty(storedPassword) || IsValidIdentityV2Hash(storedPassword))
            return false;

        if (storedPassword.Length < 44 || storedPassword.Length > 72)
            return false;

        if (storedPassword[0] != 'A' || storedPassword[1] is < 'A' or > 'P')
            return false;

        if (ContainsWhitespace(storedPassword))
            return false;

        // Case 1: Exact Identity v2 length (68) ending with "==" (characteristic of 49-byte Base64)
        // that failed valid Base64 decoding due to corruption.
        if (storedPassword.Length == IdentityV2Base64Length
            && storedPassword.EndsWith("==", StringComparison.Ordinal))
            return true;

        // Case 2: Truncated or corrupted Base64 payload (length 44..72) containing explicit Base64
        // non-alphanumeric characters ('+', '/', or '=') and only Base64 characters.
        var hasBase64Marker = false;
        foreach (var ch in storedPassword)
        {
            if (ch is '+' or '/' or '=')
                hasBase64Marker = true;
            else if (!char.IsAsciiLetterOrDigit(ch))
                return false;
        }

        if (!hasBase64Marker)
            return false;

        // Confirm first 4 chars decode byte 0 == 0x00 (the Identity v2 format marker).
        Span<byte> header = stackalloc byte[3];
        return Convert.TryFromBase64Chars(storedPassword.AsSpan(0, 4), header, out var written)
            && written == 3
            && header[0] == 0x00;
    }

    private static bool IdentityV3UsesLegacyPrf(string storedHash)
    {
        // Identity v3 header layout: byte 0 = 0x01, bytes 1..4 = KeyDerivationPrf (big-endian UInt32).
        // First 8 Base64 chars decode 6 bytes (bytes 0..5), covering marker + full PRF uint32.
        if (storedHash.Length < 8)
            return false;

        Span<byte> header = stackalloc byte[6];
        if (!Convert.TryFromBase64Chars(storedHash.AsSpan(0, 8), header, out var written) || written < 5)
            return false;

        var prf = (KeyDerivationPrf)BinaryPrimitives.ReadUInt32BigEndian(header.Slice(1, 4));
        return prf != KeyDerivationPrf.HMACSHA512;
    }

    private static bool ContainsWhitespace(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
                return true;
        }
        return false;
    }

    private static int CountChar(string value, char target)
    {
        var count = 0;
        foreach (var ch in value)
        {
            if (ch == target)
                count++;
        }
        return count;
    }

    private static bool IsEncodedPayload(ReadOnlySpan<char> span)
    {
        foreach (var ch in span)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '+' or '/' or '=' or '$' or '.' or '-' or '_' or ','))
                return false;
        }
        return true;
    }

    private static bool IsHexOrBase64Payload(ReadOnlySpan<char> span)
    {
        foreach (var ch in span)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '+' or '/' or '=' or '-' or '_'))
                return false;
        }
        return true;
    }

    private static bool IsValidBase64String(string value)
    {
        if (value.Length % 4 != 0 || ContainsWhitespace(value))
            return false;

        var decodedCapacity = (value.Length / 4) * 3;
        Span<byte> buffer = decodedCapacity <= 256
            ? stackalloc byte[decodedCapacity]
            : new byte[decodedCapacity];
        return Convert.TryFromBase64String(value, buffer, out _);
    }
}
