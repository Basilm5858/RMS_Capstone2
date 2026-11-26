using Microsoft.EntityFrameworkCore;
using RMS_BACKEND.Data;
using Xunit;

namespace RMS_BACKEND.Tests;

[Collection(IsolatedRmsDatabaseCollection.Name)]
public class SchemaCompatibilityTests(IsolatedRmsDatabaseFixture fixture)
{
    [Fact]
    [Trait("Category", "SchemaCompatibility")]
    public async Task All_entity_sets_are_queryable_from_isolated_migrated_RMS_schema()
    {
        await using var db = fixture.CreateDbContext();

        Assert.Equal(fixture.DatabaseName, db.Database.GetDbConnection().Database);
        Assert.NotEqual("RMS", db.Database.GetDbConnection().Database);
        Assert.True(await db.EmployeeLevels.CountAsync() >= 2);
        Assert.True(await db.Statuses.CountAsync() >= 11);
        Assert.True(await db.TransactionTypes.CountAsync() >= 5);
        Assert.True(await db.Employees.CountAsync() >= 5);
        Assert.True(await db.Transactions.CountAsync() >= 3);

        // CountAsync alone does not select mapped columns or related entities.
        Assert.NotNull(await db.Employees.Include(e => e.EmployeeLevel)
            .Include(e => e.Department).FirstAsync());
        Assert.NotNull(await db.Transactions.Include(t => t.TransactionType)
            .Include(t => t.Status).FirstAsync());

        // Same read-only gate used before EF baseline adoption.
        Assert.Empty(await RmsSchemaVerifier.VerifyAsync(db));
    }
}
