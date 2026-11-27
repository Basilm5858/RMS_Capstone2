using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Cryptography;
using RMS_BACKEND.Models;
using RMS_BACKEND.Security;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Strictly in-memory, database-free unit tests for <see cref="InitialAdminProvisioner"/> and
/// <see cref="PasswordProtector"/>. Never connects to SQL Server or LocalDB.
/// </summary>
public sealed class InitialAdminProvisionerTests
{
    private static string NewRandomPassword(int length = 24)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*";
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    [Trait("Category", "InitialAdminProvisioner")]
    [Fact]
    public void Provisioned_initial_hr_stores_salted_hash_never_plaintext_and_verifies()
    {
        var rawPassword = NewRandomPassword(20);

        var first = InitialAdminProvisioner.CreateInitialHrEmployee("HR-001", "Initial HR", rawPassword, rawPassword);
        var second = InitialAdminProvisioner.CreateInitialHrEmployee("HR-001", "Initial HR", rawPassword, rawPassword);

        // Expected bootstrap HR account shape
        Assert.Equal(1, first.Id);
        Assert.Equal("HR-001", first.Code);
        Assert.Equal("Initial HR", first.Name);
        Assert.Equal(10, first.DepartmentID);
        Assert.Equal(2, first.EmployeeLevelId);
        Assert.Equal(EmployeeRole.Manager, first.EmployeeRole);
        Assert.False(first.IsDeleted);

        // Never plaintext; Identity v3 PBKDF2-HMAC-SHA512 salted hash
        Assert.NotEqual(rawPassword, first.Password);
        Assert.DoesNotContain(rawPassword, first.Password, StringComparison.Ordinal);
        Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, first.Password, StringComparison.Ordinal);
        Assert.NotEqual(first.Password, second.Password); // unique random salt per hash

        // Correct password verifies; wrong passwords are rejected
        Assert.True(PasswordProtector.Verify(first, rawPassword));
        Assert.False(PasswordProtector.Verify(first, rawPassword + "x"));
        Assert.False(PasswordProtector.Verify(first, rawPassword.ToUpperInvariant()));
        Assert.False(PasswordProtector.Verify(first, ""));
    }

    [Trait("Category", "InitialAdminProvisioner")]
    [Theory]
    [InlineData(9)]
    [InlineData(32)]
    [InlineData(128)]
    public void Provisioned_hash_fits_Employees_Password_nvarchar200_without_truncation(int passwordLength)
    {
        var maxLengthAttr = typeof(Employee)
            .GetProperty(nameof(Employee.Password))!
            .GetCustomAttribute<MaxLengthAttribute>();
        Assert.NotNull(maxLengthAttr);
        Assert.Equal(PasswordProtector.MaxStoredPasswordLength, maxLengthAttr!.Length);
        Assert.Equal(200, maxLengthAttr.Length);

        var password = NewRandomPassword(passwordLength);
        var employee = InitialAdminProvisioner.CreateInitialHrEmployee("HR-LEN", "Length Test", password, password);

        Assert.InRange(employee.Password.Length, 1, maxLengthAttr.Length);
        Assert.Equal(84, employee.Password.Length); // ASP.NET Core Identity v3 PBKDF2-HMAC-SHA512 Base64 length
        Assert.True(employee.Password.Trim().Length > 0); // satisfies CK_RMS_Employees_PasswordNotEmpty
        Assert.True(PasswordProtector.Verify(employee, password));
    }

    [Trait("Category", "InitialAdminProvisioner")]
    [Fact]
    public void Unicode_password_hashes_within_column_limit_and_verifies()
    {
        var unicodePassword = "مرحبا-HR-Secure-2026!✓";
        var employee = InitialAdminProvisioner.CreateInitialHrEmployee("HR-UNI", "Unicode HR", unicodePassword, unicodePassword);

        Assert.NotEqual(unicodePassword, employee.Password);
        Assert.InRange(employee.Password.Length, 1, PasswordProtector.MaxStoredPasswordLength);
        Assert.True(PasswordProtector.Verify(employee, unicodePassword));
        Assert.False(PasswordProtector.Verify(employee, unicodePassword + "!"));
    }

    [Trait("Category", "InitialAdminProvisioner")]
    [Fact]
    public void Validation_errors_never_leak_raw_password_credentials()
    {
        const string sentinel = "SecretSentinel#987654321";

        var mismatchEx = Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.CreateInitialHrEmployee("HR-001", "HR", sentinel, sentinel + "_diff"));
        Assert.DoesNotContain(sentinel, mismatchEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, mismatchEx.ToString(), StringComparison.Ordinal);

        const string shortSecret = "Short#12";
        var shortEx = Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.CreateInitialHrEmployee("HR-001", "HR", shortSecret, shortSecret));
        Assert.DoesNotContain(shortSecret, shortEx.Message, StringComparison.Ordinal);

        var longSecret = sentinel + new string('A', 120);
        var longEx = Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.CreateInitialHrEmployee("HR-001", "HR", longSecret, longSecret));
        Assert.DoesNotContain(sentinel, longEx.Message, StringComparison.Ordinal);

        var whitespaceSecret = "            ";
        Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.CreateInitialHrEmployee("HR-001", "HR", whitespaceSecret, whitespaceSecret));

        var badCodeEx = Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.CreateInitialHrEmployee("", "HR", sentinel, sentinel));
        Assert.DoesNotContain(sentinel, badCodeEx.Message, StringComparison.Ordinal);
    }

    [Trait("Category", "InitialAdminProvisioner")]
    [Fact]
    public void Existing_hashed_credentials_verify_and_corrupted_hashes_fail_closed_without_plaintext_fallback()
    {
        var rawPassword = NewRandomPassword(18);
        var employee = new Employee { Id = 42, Code = "EMP-HASH" };
        var storedHash = PasswordProtector.Hash(employee, rawPassword);
        employee.Password = storedHash;

        Assert.True(PasswordProtector.Verify(employee, rawPassword));
        Assert.False(PasswordProtector.Verify(employee, rawPassword + "wrong"));

        // Passing the stored hash string itself as the password must never authenticate
        Assert.False(PasswordProtector.Verify(employee, storedHash));

        // Corrupted AQAAAA-prefixed hash must fail closed (never fall back to plaintext equality)
        const string corruptedHash = "AQAAAA_CORRUPTED_NOT_VALID_BASE64!!!";
        employee.Password = corruptedHash;
        Assert.False(PasswordProtector.Verify(employee, corruptedHash));
        Assert.False(PasswordProtector.Verify(employee, rawPassword));
    }

    [Trait("Category", "InitialAdminProvisioner")]
    [Fact]
    public void Legacy_plaintext_credentials_follow_compatibility_policy_and_reject_mismatches()
    {
        const string legacySecret = "LegacyPlaintext2026!";
        var employee = new Employee { Id = 7, Code = "EMP-LEG", Password = legacySecret };

        Assert.True(PasswordProtector.Verify(employee, legacySecret));
        Assert.False(PasswordProtector.Verify(employee, "legacyplaintext2026!"));
        Assert.False(PasswordProtector.Verify(employee, "WrongSecret2026!"));
        Assert.False(PasswordProtector.Verify(employee, ""));
        Assert.False(PasswordProtector.Verify(employee, null!));

        employee.Password = "";
        Assert.False(PasswordProtector.Verify(employee, ""));
        Assert.False(PasswordProtector.Verify(null!, legacySecret));
    }

    [Trait("Category", "InitialAdminProvisioner")]
    [Fact]
    public void Bootstrap_precondition_guards_preserve_database_employee_and_lookup_protections()
    {
        // Valid empty-employee RMS with lookups passes
        InitialAdminProvisioner.ValidateBootstrapPreconditions(
            databaseName: "RMS",
            hasExistingEmployees: false,
            hasHrDepartmentStatus: true,
            hasLevelTwo: true);

        // Non-RMS database rejected
        var wrongDbEx = Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.ValidateBootstrapPreconditions("RMS_Other", false, true, true));
        Assert.Contains("restricted to RMS", wrongDbEx.Message, StringComparison.Ordinal);

        // Existing employees rejected (preserves account history)
        var existingEmpEx = Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.ValidateBootstrapPreconditions("RMS", true, true, true));
        Assert.Contains("Existing employees found", existingEmpEx.Message, StringComparison.Ordinal);

        // Missing HR department status or Level 2 rejected
        var missingDeptEx = Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.ValidateBootstrapPreconditions("RMS", false, false, true));
        Assert.Contains("RMS lookups are missing", missingDeptEx.Message, StringComparison.Ordinal);

        var missingLevelEx = Assert.Throws<InvalidOperationException>(() =>
            InitialAdminProvisioner.ValidateBootstrapPreconditions("RMS", false, true, false));
        Assert.Contains("RMS lookups are missing", missingLevelEx.Message, StringComparison.Ordinal);
    }
}
