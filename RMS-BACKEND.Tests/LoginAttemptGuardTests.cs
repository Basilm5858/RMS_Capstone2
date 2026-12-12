using Microsoft.Extensions.DependencyInjection;
using RMS_BACKEND.Data;
using RMS_BACKEND.Security;
using Xunit;

namespace RMS_BACKEND.Tests;

[Collection(IsolatedRmsDatabaseCollection.Name)]
public class LoginAttemptGuardTests(IsolatedRmsDatabaseFixture fixture)
{
    [Trait("Category", "AccountRateLimit")]
    [Fact]
    public async Task One_account_is_limited_after_five_attempts_independent_of_ip()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var guard = scope.ServiceProvider.GetRequiredService<LoginAttemptGuard>();
        var code = "RMS_AUTOTEST_LIMIT_" + Guid.NewGuid().ToString("N");
        try
        {
            for (var i = 0; i < 5; i++) Assert.True(await guard.TryAcquireAsync(code));
            Assert.False(await guard.TryAcquireAsync(code));
        }
        finally { await guard.ClearAsync(code); }
    }

    [Trait("Category", "Bootstrap")]
    [Fact]
    public async Task Bootstrap_refuses_to_touch_populated_or_non_primary_RMS()
    {
        using var factory = fixture.CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => InitialAdminProvisioner.EnsureEmptyRmsAsync(db));
    }
}
