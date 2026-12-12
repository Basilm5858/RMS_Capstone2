using RMS_BACKEND.Services;
using Xunit;

namespace RMS_BACKEND.Tests;

public class ManagerDecisionTests
{
    [Trait("Category", "Authorization")]
    [Theory]
    [InlineData(4, 5, 1, false)]
    [InlineData(4, 5, 4, true)]
    [InlineData(null, 5, 4, false)]
    [InlineData(4, 4, 4, false)]
    public void Manager_may_decide_only_for_direct_reports_and_never_themself(int? requestOwnerManagerId, int requestOwnerId, int approverId, bool allowed)
    {
        var stateMachine = new RequestStateMachineService();
        Assert.Equal(allowed, stateMachine.CanApprove(TransactionStatus.Pending,
            "Manager", 8, requestOwnerManagerId, requestOwnerId, approverId));
        Assert.Equal(allowed, stateMachine.CanReject(TransactionStatus.Pending,
            "Manager", 8, requestOwnerManagerId, requestOwnerId, approverId));
    }

    [Theory]
    [InlineData("HR")]
    [InlineData("Board")]
    public void Organization_approvers_cannot_approve_or_reject_their_own_request(string role)
    {
        var stateMachine = new RequestStateMachineService();
        Assert.False(stateMachine.CanApprove(TransactionStatus.Pending, role, 10, null, 1, 1));
        Assert.False(stateMachine.CanReject(TransactionStatus.Pending, role, 10, null, 1, 1));
    }
}
