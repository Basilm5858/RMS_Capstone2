using RMS_BACKEND.Repositories;
using Xunit;

namespace RMS_BACKEND.Tests;

[Collection(IsolatedRmsDatabaseCollection.Name)]
public class IdentifierAllocationTests(IsolatedRmsDatabaseFixture fixture)
{
    [Trait("Category", "IdentifierAllocation")]
    [Fact]
    public async Task Independent_requests_get_distinct_transaction_ids()
    {
        await using var db1 = fixture.CreateDbContext();
        await using var db2 = fixture.CreateDbContext();
        var repo1 = new TransactionRepository(db1);
        var repo2 = new TransactionRepository(db2);
        var ids = await Task.WhenAll(repo1.GetNextIdAsync(), repo2.GetNextIdAsync());
        Assert.NotEqual(ids[0], ids[1]);
    }

    [Trait("Category", "IdentifierAllocation")]
    [Fact]
    public async Task Independent_employee_creations_get_distinct_ids()
    {
        await using var db1 = fixture.CreateDbContext();
        await using var db2 = fixture.CreateDbContext();
        var repo1 = new EmployeeRepository(db1);
        var repo2 = new EmployeeRepository(db2);
        var ids = await Task.WhenAll(repo1.GetNextIdAsync(), repo2.GetNextIdAsync());
        Assert.NotEqual(ids[0], ids[1]);
        Assert.All(ids, id => Assert.True(id > 5));
    }
}
