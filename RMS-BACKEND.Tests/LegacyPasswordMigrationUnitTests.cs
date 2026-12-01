using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using RMS_BACKEND.Models;
using RMS_BACKEND.Security;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Strictly in-memory, database-free unit tests for <see cref="PasswordProtector"/> verification
/// classification, rehash detection (Identity V2, V3 low iterations, V3 HMAC-SHA256 PRF),
/// malformed V2/V3 fail-closed behavior, and structural unsupported-format recognition.
/// Never connects to SQL Server or LocalDB.
/// </summary>
public sealed class LegacyPasswordMigrationUnitTests
{
    private static string NewSyntheticPassword(int length = 20)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*";
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    internal static string CreateHistoricalIdentityV3Hash(string password, KeyDerivationPrf prf, int iterationCount)
    {
        const int saltLength = 16;
        const int subkeyLength = 32;
        var salt = RandomNumberGenerator.GetBytes(saltLength);
        var subkey = KeyDerivation.Pbkdf2(password, salt, prf, iterationCount, subkeyLength);

        var outputBytes = new byte[13 + saltLength + subkeyLength];
        outputBytes[0] = 0x01; // ASP.NET Core Identity v3 format marker
        BinaryPrimitives.WriteUInt32BigEndian(outputBytes.AsSpan(1, 4), (uint)prf);
        BinaryPrimitives.WriteUInt32BigEndian(outputBytes.AsSpan(5, 4), (uint)iterationCount);
        BinaryPrimitives.WriteUInt32BigEndian(outputBytes.AsSpan(9, 4), saltLength);
        Buffer.BlockCopy(salt, 0, outputBytes, 13, saltLength);
        Buffer.BlockCopy(subkey, 0, outputBytes, 13 + saltLength, subkeyLength);
        return Convert.ToBase64String(outputBytes);
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Legacy_plaintext_verification_returns_legacy_success_classification()
    {
        var legacySecret = "LegacyPlaintext#" + NewSyntheticPassword(8);
        var employee = new Employee { Id = 10, Code = "EMP-LEG", Password = legacySecret };

        var status = PasswordProtector.VerifyDetailed(employee, legacySecret);

        Assert.Equal(PasswordVerificationStatus.SuccessLegacyPlaintext, status);
        Assert.True(PasswordProtector.IsSuccess(status));
        Assert.True(PasswordProtector.RequiresRehash(status));
        Assert.True(PasswordProtector.Verify(employee, legacySecret));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Theory]
    [InlineData("WrongSecret2026!")]
    [InlineData("legacyplaintext2026!")]
    [InlineData("LegacyPlaintext2026! ")]
    [InlineData(" LegacyPlaintext2026!")]
    [InlineData("")]
    [InlineData(null)]
    public void Incorrect_legacy_password_returns_failed(string? candidate)
    {
        var employee = new Employee { Id = 11, Code = "EMP-LEG-2", Password = "LegacyPlaintext2026!" };

        var status = PasswordProtector.VerifyDetailed(employee, candidate!);

        Assert.Equal(PasswordVerificationStatus.Failed, status);
        Assert.False(PasswordProtector.IsSuccess(status));
        Assert.False(PasswordProtector.RequiresRehash(status));
        Assert.False(PasswordProtector.Verify(employee, candidate!));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Valid_current_identity_hash_returns_success_without_requiring_rehash()
    {
        var rawPassword = NewSyntheticPassword(22);
        var employee = new Employee { Id = 12, Code = "EMP-MOD" };
        employee.Password = PasswordProtector.Hash(employee, rawPassword);

        var status = PasswordProtector.VerifyDetailed(employee, rawPassword);

        Assert.Equal(PasswordVerificationStatus.Success, status);
        Assert.True(PasswordProtector.IsSuccess(status));
        Assert.False(PasswordProtector.RequiresRehash(status));
        Assert.True(PasswordProtector.Verify(employee, rawPassword));

        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, rawPassword + "x"));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, employee.Password));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Identity_v3_hash_with_lower_iterations_returns_success_rehash_needed()
    {
        Assert.True(PasswordProtector.ActiveIterationCount >= 100_000);
        var rawPassword = NewSyntheticPassword(18);
        var employee = new Employee { Id = 13, Code = "EMP-LOWITER" };
        var lowerIterHasher = new PasswordHasher<Employee>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
            IterationCount = 10_000
        }));
        employee.Password = lowerIterHasher.HashPassword(employee, rawPassword);
        Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, employee.Password, StringComparison.Ordinal);

        var status = PasswordProtector.VerifyDetailed(employee, rawPassword);

        Assert.Equal(PasswordVerificationStatus.SuccessRehashNeeded, status);
        Assert.True(PasswordProtector.IsSuccess(status));
        Assert.True(PasswordProtector.RequiresRehash(status));
        Assert.True(PasswordProtector.Verify(employee, rawPassword));

        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, rawPassword + "x"));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, employee.Password));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Theory]
    [InlineData(10_000)]
    [InlineData(100_000)]
    public void Identity_v3_hmac_sha256_prf_hash_returns_success_rehash_needed(int iterationCount)
    {
        var rawPassword = NewSyntheticPassword(18);
        var employee = new Employee
        {
            Id = 130,
            Code = "EMP-V3-SHA256",
            Password = CreateHistoricalIdentityV3Hash(rawPassword, KeyDerivationPrf.HMACSHA256, iterationCount)
        };
        Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, employee.Password, StringComparison.Ordinal);

        var status = PasswordProtector.VerifyDetailed(employee, rawPassword);

        Assert.Equal(PasswordVerificationStatus.SuccessRehashNeeded, status);
        Assert.True(PasswordProtector.IsSuccess(status));
        Assert.True(PasswordProtector.RequiresRehash(status));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, rawPassword + "x"));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, employee.Password));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Identity_v2_hashes_across_salt_nibbles_return_success_rehash_needed_and_never_accept_hash_as_plaintext()
    {
        var rawPassword = NewSyntheticPassword(18);
        var v2Hasher = new PasswordHasher<Employee>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2
        }));

        // Verify multiple freshly generated V2 hashes (covering varied random salt nibbles 'A'..'P').
        for (var i = 0; i < 8; i++)
        {
            var employee = new Employee { Id = 14 + i, Code = $"EMP-V2-{i}" };
            employee.Password = v2Hasher.HashPassword(employee, rawPassword);

            Assert.Equal(PasswordVerificationStatus.SuccessRehashNeeded, PasswordProtector.VerifyDetailed(employee, rawPassword));
            Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, rawPassword + "x"));
            Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, employee.Password));
        }
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Malformed_or_truncated_identity_v2_candidates_fail_closed_without_plaintext_fallback()
    {
        var v2Hasher = new PasswordHasher<Employee>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2
        }));
        var validV2 = v2Hasher.HashPassword(new Employee { Id = 140 }, NewSyntheticPassword(16));

        // 1. Corrupted 68-char Identity V2 hash retaining trailing "=="
        var corrupted68 = validV2[..20] + "!" + validV2[21..];
        Assert.Equal(68, corrupted68.Length);
        Assert.EndsWith("==", corrupted68, StringComparison.Ordinal);

        // 2. Truncated Identity V2 Base64 payload (48 chars with explicit '+' or '/' or '=')
        var truncated48 = validV2[..44] + "+/==";
        // 3. Truncated Identity V2 Base64 payload (60 chars with '=' padding)
        var truncated60 = validV2[..58] + "==";

        foreach (var malformedV2 in new[] { corrupted68, truncated48, truncated60 })
        {
            var employee = new Employee { Id = 141, Code = "EMP-BADV2", Password = malformedV2 };
            Assert.True(PasswordProtector.IsMalformedIdentityV2Candidate(malformedV2));
            Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, malformedV2));
            Assert.False(PasswordProtector.Verify(employee, malformedV2));
        }
    }

    [Trait("Category", "PasswordLifecycle")]
    [Theory]
    [InlineData("AQAAAA_CORRUPTED_NOT_VALID_BASE64!!!")]
    [InlineData("AQAAAAIAAA==")]
    [InlineData("AQAAAA")]
    [InlineData("AQAAAAkAAADoAwAAABAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Malformed_AQAAAA_values_fail_closed_and_never_fall_back_to_plaintext(string malformedHash)
    {
        var employee = new Employee { Id = 15, Code = "EMP-BAD", Password = malformedHash };

        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, malformedHash));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, "SomePassword123!"));
        Assert.False(PasswordProtector.Verify(employee, malformedHash));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Theory]
    [InlineData("$2a$10$N9qo8uLOickgx2ZMRZoMyeIjZAgcfl7p92ldGxad68LJZdL17lhWy")]
    [InlineData("$2b$12$abcdefghijklmnopqrstuvwxyz0123456789012345678901234")]
    [InlineData("$2y$10$abcdefghijklmnopqrstuv1234567890123456789012345678901")]
    [InlineData("$2b$12$truncated_bcrypt_candidate")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=4$c29tZXNhbHQ$RdescudvJCsgt3ub+b+dWRWJTmaaJObG")]
    [InlineData("$argon2i$v=19$m=65536,t=3,p=4$c29tZXNhbHQ$RdescudvJCsgt3ub+b+dWRWJTmaaJObG")]
    [InlineData("$scrypt$ln=16,r=8,p=1$c29tZXNhbHQ$hashvalue")]
    [InlineData("$7$C6..../....SodiumChloride$kBGj9fHznVYFQMEn/qDCfrDevf9YDtcSiB6/00")]
    [InlineData("$pbkdf2-sha256$29000$c29tZXNhbHQ$hashvalue1234567890")]
    [InlineData("$1$saltsalt$hasheddigestvalue12345")]
    [InlineData("$5$rounds=5000$usesomesillystri$hashvalue")]
    [InlineData("$6$rounds=5000$usesomesillystri$D4IrlXatmP7rx3P3InaxBeoomnAihCKRVQP22JZ6EY47Wc6BkroIuUUBOov1i.S5KPgErtP/EN5mcO.ChWQW21")]
    [InlineData("$y$j9T$saltsaltsalt$hashvalue1234567890")]
    [InlineData("$apr1$saltsalt$hasheddigestvalue12345")]
    [InlineData("pbkdf2_sha256$260000$saltvalue$hashvalue=")]
    [InlineData("{SSHA}6k2+5r8q9x0y1z2a3b4c5d6e7f8g9h0i")]
    [InlineData("{ssha}6k2+5r8q9x0y1z2a3b4c5d6e7f8g9h0i")]
    [InlineData("{SHA256}e3b0c44298fc1c149afbf4c8996fb924")]
    [InlineData("sha256:e3b0c44298fc1c149afbf4c8996fb924")]
    [InlineData("SHA256:E3B0C44298FC1C149AFBF4C8996FB924")]
    [InlineData("md5:d41d8cd98f00b204e9800998ecf8427e")]
    [InlineData("MD5:D41D8CD98F00B204E9800998ECF8427E")]
    [InlineData("AgAAAAIAAAABAgMEBQYHCAkKCwwNDg8QERITFBUWFxgZGhscHR4fICEiIw==")]
    [InlineData("AQAABQAAAAABAgMEBQYHCAkKCwwNDg8QERITFBUWFxgZGhscHR4fICEiIw==")]
    public void Unknown_or_unsupported_encoded_hash_formats_fail_closed_without_plaintext_fallback(string unsupportedEncoded)
    {
        var employee = new Employee { Id = 16, Code = "EMP-UNSUP", Password = unsupportedEncoded };

        Assert.True(PasswordProtector.IsUnsupportedEncodedHashFormat(unsupportedEncoded));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, unsupportedEncoded));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, "CandidatePass123!"));
        Assert.False(PasswordProtector.Verify(employee, unsupportedEncoded));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Theory]
    [InlineData("$Secret$2026!")]
    [InlineData("$1$MillionDollar")]
    [InlineData("$5$MyPass2026")]
    [InlineData("$6$Secret999")]
    [InlineData("$7$LuckySeven!")]
    [InlineData("$Y$temPass2026")]
    [InlineData("$y$MyLongLegacyPasswordWithoutThirdDelimiter2026")]
    [InlineData("$2a$helloWorld2026")]
    [InlineData("md5:myPassword")]
    [InlineData("MD5:MyLongLegacyPlaintextPasswordWithPunctuation!2026")]
    [InlineData("sha1:helloWorld!")]
    [InlineData("{sha}12345")]
    [InlineData("{md5} my secret passphrase with spaces 2026")]
    [InlineData("AQAA12345")]
    [InlineData("AQAA-my-long-legacy-password-2026!")]
    [InlineData("AdminLegacyPassword2026!")]
    [InlineData("AA12345678901234567890")]
    [InlineData("APasswordPhraseThatIsLongAndStartsWithAP2026123456")]
    public void Legitimate_legacy_plaintext_sharing_short_prefixes_remains_compatible(string legacyPlaintext)
    {
        var employee = new Employee { Id = 17, Code = "EMP-COMPAT", Password = legacyPlaintext };

        Assert.False(PasswordProtector.IsMalformedIdentityV2Candidate(legacyPlaintext));
        Assert.False(PasswordProtector.IsUnsupportedEncodedHashFormat(legacyPlaintext));
        Assert.Equal(PasswordVerificationStatus.SuccessLegacyPlaintext, PasswordProtector.VerifyDetailed(employee, legacyPlaintext));
        Assert.True(PasswordProtector.Verify(employee, legacyPlaintext));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Theory]
    [InlineData(9)]
    [InlineData(32)]
    [InlineData(128)]
    public void Hash_generation_produces_valid_identity_v3_hash_fitting_nvarchar200(int length)
    {
        var rawPassword = NewSyntheticPassword(length);
        var employee = new Employee { Id = 18, Code = "EMP-HASH" };

        var firstHash = PasswordProtector.Hash(employee, rawPassword);
        var secondHash = PasswordProtector.Hash(employee, rawPassword);

        Assert.NotEqual(rawPassword, firstHash);
        Assert.NotEqual(firstHash, secondHash); // distinct random salts
        Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, firstHash, StringComparison.Ordinal);
        Assert.InRange(firstHash.Length, 1, PasswordProtector.MaxStoredPasswordLength);

        employee.Password = firstHash;
        Assert.Equal(PasswordVerificationStatus.Success, PasswordProtector.VerifyDetailed(employee, rawPassword));
        Assert.False(PasswordProtector.RequiresRehash(PasswordProtector.VerifyDetailed(employee, rawPassword)));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void RequiresRehash_is_false_for_current_success_and_failed_and_true_for_upgrade_statuses()
    {
        Assert.False(PasswordProtector.RequiresRehash(PasswordVerificationStatus.Success));
        Assert.False(PasswordProtector.RequiresRehash(PasswordVerificationStatus.Failed));
        Assert.True(PasswordProtector.RequiresRehash(PasswordVerificationStatus.SuccessRehashNeeded));
        Assert.True(PasswordProtector.RequiresRehash(PasswordVerificationStatus.SuccessLegacyPlaintext));
    }
}
