using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RMS_BACKEND.Controllers;
using RMS_BACKEND.DTOs;
using RMS_BACKEND.Models;
using RMS_BACKEND.Security;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Strictly in-memory, database-free unit tests covering the full application password lifecycle
/// across <see cref="AuthController.TryApplyPasswordChange"/>, <see cref="EmployeesController.TrySetInitialPassword"/>,
/// and <see cref="PasswordProtector"/>. Never connects to SQL Server or LocalDB.
/// </summary>
public sealed class PasswordLifecycleTests
{
    private static string NewRandomPassword(int length = 20)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*";
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Hashed_account_can_change_password_old_fails_and_new_verifies_as_hash()
    {
        var oldPassword = NewRandomPassword(18);
        var newPassword = NewRandomPassword(22);
        var employee = InitialAdminProvisioner.CreateInitialHrEmployee("HR-001", "Initial HR", oldPassword, oldPassword);
        var oldHash = employee.Password;

        var error = AuthController.TryApplyPasswordChange(employee, oldPassword, newPassword);

        Assert.Null(error);
        Assert.NotEqual(newPassword, employee.Password);
        Assert.NotEqual(oldHash, employee.Password);
        Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, employee.Password, StringComparison.Ordinal);
        Assert.InRange(employee.Password.Length, 1, PasswordProtector.MaxStoredPasswordLength);
        Assert.False(PasswordProtector.Verify(employee, oldPassword));
        Assert.True(PasswordProtector.Verify(employee, newPassword));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Incorrect_current_password_is_rejected_without_modifying_stored_hash()
    {
        var currentPassword = NewRandomPassword(18);
        var wrongCurrent = NewRandomPassword(18);
        var attemptedNew = NewRandomPassword(20);
        var employee = new Employee { Id = 10, Code = "EMP-010" };
        var originalHash = PasswordProtector.Hash(employee, currentPassword);
        employee.Password = originalHash;

        var error = AuthController.TryApplyPasswordChange(employee, wrongCurrent, attemptedNew);

        Assert.Equal("Current password is incorrect", error);
        Assert.Equal(originalHash, employee.Password);
        Assert.True(PasswordProtector.Verify(employee, currentPassword));
        Assert.False(PasswordProtector.Verify(employee, attemptedNew));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Legacy_plaintext_account_can_change_password_and_migrates_to_hash()
    {
        var legacyPlaintext = "LegacySecret2026!";
        var newPassword = NewRandomPassword(24);
        var employee = new Employee { Id = 22, Code = "EMP-LEG", Password = legacyPlaintext };

        // Existing legacy login compatibility remains intact prior to password change
        Assert.True(PasswordProtector.Verify(employee, legacyPlaintext));

        var error = AuthController.TryApplyPasswordChange(employee, legacyPlaintext, newPassword);

        Assert.Null(error);
        Assert.NotEqual(newPassword, employee.Password);
        Assert.NotEqual(legacyPlaintext, employee.Password);
        Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, employee.Password, StringComparison.Ordinal);
        Assert.InRange(employee.Password.Length, 1, PasswordProtector.MaxStoredPasswordLength);
        Assert.False(PasswordProtector.Verify(employee, legacyPlaintext));
        Assert.True(PasswordProtector.Verify(employee, newPassword));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Newly_created_employee_stores_salted_hash_never_plaintext_and_verifies()
    {
        var rawPassword = NewRandomPassword(20);
        var emp1 = new Employee { Id = 101, Code = "EMP-101" };
        var emp2 = new Employee { Id = 102, Code = "EMP-102" };

        Assert.Null(EmployeesController.TrySetInitialPassword(emp1, rawPassword));
        Assert.Null(EmployeesController.TrySetInitialPassword(emp2, rawPassword));

        Assert.NotEqual(rawPassword, emp1.Password);
        Assert.DoesNotContain(rawPassword, emp1.Password, StringComparison.Ordinal);
        Assert.StartsWith(PasswordProtector.IdentityV3HashPrefix, emp1.Password, StringComparison.Ordinal);
        Assert.InRange(emp1.Password.Length, 1, PasswordProtector.MaxStoredPasswordLength);
        Assert.NotEqual(emp1.Password, emp2.Password); // unique random salt

        Assert.True(PasswordProtector.Verify(emp1, rawPassword));
        Assert.False(PasswordProtector.Verify(emp1, rawPassword + "x"));
    }

    [Trait("Category", "PasswordLifecycle")]
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("         ")]
    [InlineData("Short#12")]
    public void Invalid_passwords_never_mutate_employee_and_never_leak_secrets(string? invalidPassword)
    {
        const string currentSentinel = "CurrentSentinel#987654";
        var employee = new Employee { Id = 33, Code = "EMP-033" };
        var originalHash = PasswordProtector.Hash(employee, currentSentinel);
        employee.Password = originalHash;

        // ChangePassword invalid new password leaves stored hash untouched and leaks no secret
        var changeErr = AuthController.TryApplyPasswordChange(employee, currentSentinel, invalidPassword);
        Assert.NotNull(changeErr);
        Assert.Equal(originalHash, employee.Password);
        Assert.DoesNotContain(currentSentinel, changeErr!, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(invalidPassword))
            Assert.DoesNotContain(invalidPassword, changeErr!, StringComparison.Ordinal);

        // Same password rejected without mutating hash or leaking secret
        var sameErr = AuthController.TryApplyPasswordChange(employee, currentSentinel, currentSentinel);
        Assert.Equal("New password must be different", sameErr);
        Assert.Equal(originalHash, employee.Password);
        Assert.DoesNotContain(currentSentinel, sameErr!, StringComparison.Ordinal);

        // Overlong (>128 chars) password rejected without mutating hash or leaking secret
        var tooLong = currentSentinel + new string('Z', 120);
        var tooLongChangeErr = AuthController.TryApplyPasswordChange(employee, currentSentinel, tooLong);
        Assert.NotNull(tooLongChangeErr);
        Assert.Equal(originalHash, employee.Password);
        Assert.DoesNotContain(currentSentinel, tooLongChangeErr!, StringComparison.Ordinal);

        // CreateEmployee invalid password leaves employee.Password untouched
        var newEmp = new Employee { Id = 34, Code = "EMP-034", Password = string.Empty };
        var createErr = EmployeesController.TrySetInitialPassword(newEmp, invalidPassword);
        Assert.NotNull(createErr);
        Assert.Equal(string.Empty, newEmp.Password);

        var tooLongCreateErr = EmployeesController.TrySetInitialPassword(newEmp, tooLong);
        Assert.NotNull(tooLongCreateErr);
        Assert.Equal(string.Empty, newEmp.Password);
        Assert.DoesNotContain(currentSentinel, tooLongCreateErr!, StringComparison.Ordinal);
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public async Task ChangePassword_action_rejects_invalid_payload_before_touching_database_without_leaking_secret()
    {
        const string sentinel = "BadLen#1"; // 8 chars (<9)
        var controller = new AuthController(null!, null!, null!, null!, null!);

        var result = await controller.ChangePassword(new ChangePasswordRequestDto
        {
            CurrentPassword = "ValidCurrentPassword123",
            NewPassword = sentinel
        });

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var payloadText = badRequest.Value?.ToString() ?? string.Empty;
        Assert.DoesNotContain(sentinel, payloadText, StringComparison.Ordinal);
        Assert.DoesNotContain("ValidCurrentPassword123", payloadText, StringComparison.Ordinal);
    }

    [Trait("Category", "PasswordLifecycle")]
    [Fact]
    public void Controller_authorization_and_route_contracts_remain_preserved()
    {
        var changeMethod = typeof(AuthController).GetMethod(nameof(AuthController.ChangePassword))!;
        var changeRoute = changeMethod.GetCustomAttribute<HttpPostAttribute>();
        Assert.NotNull(changeRoute);
        Assert.Equal("change-password", changeRoute!.Template);
        Assert.Null(changeMethod.GetCustomAttribute<AllowAnonymousAttribute>()); // requires authenticated fallback policy

        var createMethod = typeof(EmployeesController).GetMethod(nameof(EmployeesController.CreateEmployee))!;
        Assert.NotNull(createMethod.GetCustomAttribute<HttpPostAttribute>());
        var hrAuth = createMethod.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(hrAuth);
        Assert.Equal("HR", hrAuth!.Roles);

        // Response DTO never exposes a Password property
        Assert.Null(typeof(EmployeeListDto).GetProperty("Password", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase));
    }
}
