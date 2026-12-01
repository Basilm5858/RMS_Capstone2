using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using RMS_BACKEND.Models;
using RMS_BACKEND.Security;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Strictly in-memory, database-free unit tests for <see cref="PasswordProtector"/> verification
/// classification, rehash detection, and fail-closed handling of malformed or unsupported hash formats.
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
    [Fact]
    public void Identity_v2_hash_returns_success_rehash_needed_and_never_accepts_hash_as_plaintext()
    {
        var rawPassword = NewSyntheticPassword(18);
        var employee = new Employee { Id = 14, Code = "EMP-V2" };
        var v2Hasher = new PasswordHasher<Employee>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2
        }));
        employee.Password = v2Hasher.HashPassword(employee, rawPassword);

        var status = PasswordProtector.VerifyDetailed(employee, rawPassword);

        Assert.Equal(PasswordVerificationStatus.SuccessRehashNeeded, status);
        Assert.True(PasswordProtector.IsSuccess(status));
        Assert.True(PasswordProtector.RequiresRehash(status));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, rawPassword + "x"));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, employee.Password));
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
    [InlineData("$argon2id$v=19$m=65536,t=3,p=4$c29tZXNhbHQ$RdescudvJCsgt3ub+b+dWRWJTmaaJObG")]
    [InlineData("$argon2i$v=19$m=65536,t=3,p=4$c29tZXNhbHQ$RdescudvJCsgt3ub+b+dWRWJTmaaJObG")]
    [InlineData("$scrypt$ln=16,r=8,p=1$c29tZXNhbHQ$hashvalue")]
    [InlineData("$6$rounds=5000$usesomesillystri$D4IrlXatmP7rx3P3InaxBeoomnAihCKRVQP22JZ6EY47Wc6BkroIuUUBOov1i.S5KPgErtP/EN5mcO.ChWQW21")]
    [InlineData("$5$rounds=5000$usesomesillystri$hashvalue")]
    [InlineData("pbkdf2_sha256$260000$saltvalue$hashvalue=")]
    [InlineData("{SSHA}6k2+5r8q9x0y1z2a3b4c5d6e7f8g9h0i")]
    [InlineData("{SHA256}e3b0c44298fc1c149afbf4c8996fb924")]
    [InlineData("sha256:e3b0c44298fc1c149afbf4c8996fb924")]
    [InlineData("AgAAAAIAAAABAgMEBQYHCAkKCwwNDg8QERITFBUWFxgZGhscHR4fICEiIw==")]
    [InlineData("AQAA_UNKNOWN_MARKER_PAYLOAD")]
    public void Unknown_or_unsupported_encoded_hash_formats_fail_closed_without_plaintext_fallback(string unsupportedEncoded)
    {
        var employee = new Employee { Id = 16, Code = "EMP-UNSUP", Password = unsupportedEncoded };

        Assert.True(PasswordProtector.IsUnsupportedEncodedHashFormat(unsupportedEncoded));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, unsupportedEncoded));
        Assert.Equal(PasswordVerificationStatus.Failed, PasswordProtector.VerifyDetailed(employee, "CandidatePass123!"));
        Assert.False(PasswordProtector.Verify(employee, unsupportedEncoded));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Legacy_plaintext_containing_dollar_signs_is_not_misclassified_as_encoded_hash()
    {
        const string legacyWithDollar = "$Secret$2026!";
        var employee = new Employee { Id = 17, Code = "EMP-DOLLAR", Password = legacyWithDollar };

        Assert.False(PasswordProtector.IsUnsupportedEncodedHashFormat(legacyWithDollar));
        Assert.Equal(PasswordVerificationStatus.SuccessLegacyPlaintext, PasswordProtector.VerifyDetailed(employee, legacyWithDollar));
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
