using RMS_BACKEND.Models;
using RMS_BACKEND.Services;
using Xunit;

namespace RMS_BACKEND.Tests;

public class LeavePolicyTests
{
    [Fact]
    public void Sick_leave_has_visible_days_but_no_paid_balance_impact()
    {
        var calculation = new LeaveCalculationService();
        var request = new Transaction { StartDate = new DateTime(2026, 11, 1), EndDate = new DateTime(2026, 11, 3) };
        var sick = new TransactionType { Id = 1, Unit = 1, Sign = 0 };

        Assert.Equal(3, calculation.CalculateLeaveDays(request, sick));
        Assert.Equal(0, calculation.CalculateBalanceImpact(request, sick));
    }

    [Fact]
    public void Unpaid_leave_has_visible_days_but_no_paid_balance_impact()
    {
        var calculation = new LeaveCalculationService();
        var request = new Transaction { StartDate = new DateTime(2026, 11, 1), EndDate = new DateTime(2026, 11, 2) };
        var unpaid = new TransactionType { Id = 5, Unit = 1, Sign = 0 };

        Assert.Equal(2, calculation.CalculateLeaveDays(request, unpaid));
        Assert.Equal(0, calculation.CalculateBalanceImpact(request, unpaid));
    }
}
