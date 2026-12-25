using MiroWorld.Core;

namespace MiroWorld.Tests;

public sealed class OwnershipCoordinatorTests
{
    [Fact]
    public async Task ConcurrentAssignmentsLeaveOneOwnerPerWindowAndKeepOtherWindowsIndependent()
    {
        var coordinator = new OwnershipCoordinator();
        coordinator.SetWindowOwner(200, OwnerRole.Human);
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() =>
            coordinator.SetWindowOwner(100, i % 2 == 0 ? OwnerRole.Agent : OwnerRole.Human))));
        var final = coordinator.SetWindowOwner(100, OwnerRole.Agent);
        Assert.Equal(final.Owner, coordinator.GetApplicationLease(100)!.Owner);
        Assert.Equal(100L, coordinator.GetApplicationLease(100)!.Hwnd);
        Assert.Equal(OwnerRole.Human, coordinator.GetApplicationLease(200)!.Owner);
    }

    [Fact]
    public void HumanPreemptsGlobalInputAndOnlyReturningFocusedWindowReleasesItToAgent()
    {
        var coordinator = new OwnershipCoordinator();
        Assert.Equal(OwnerRole.Agent, coordinator.SetWindowOwner(100, OwnerRole.Agent).InputHolder);
        Assert.Equal(100L, coordinator.CurrentInputLease!.FocusedHwnd);
        Assert.Equal(OwnerRole.Human, coordinator.SetWindowOwner(200, OwnerRole.Human).InputHolder);
        Assert.Equal(200L, coordinator.CurrentInputLease!.FocusedHwnd);
        Assert.Equal(OwnerRole.Agent, coordinator.GetApplicationLease(100)!.Owner);
        Assert.Equal(OwnerRole.Human, coordinator.SetWindowOwner(100, OwnerRole.Agent).InputHolder);
        coordinator.SetWindowOwner(300, OwnerRole.Human);
        Assert.Equal(300L, coordinator.CurrentInputLease!.FocusedHwnd);
        Assert.Equal(OwnerRole.Human, coordinator.SetWindowOwner(200, OwnerRole.Agent).InputHolder);
        Assert.Equal(OwnerRole.Agent, coordinator.SetWindowOwner(300, OwnerRole.Agent).InputHolder);
    }

    [Fact]
    public void DisconnectClearsAllWindowAndInputLeases()
    {
        var coordinator = new OwnershipCoordinator();
        coordinator.SetWindowOwner(100, OwnerRole.Agent);
        coordinator.SetWindowOwner(200, OwnerRole.Human);
        coordinator.ReleaseAllOnDisconnect();
        coordinator.ReleaseAllOnDisconnect();
        Assert.Null(coordinator.GetApplicationLease(100));
        Assert.Null(coordinator.GetApplicationLease(200));
        Assert.Null(coordinator.CurrentInputLease);
        Assert.Equal(OwnerRole.Agent, coordinator.SetWindowOwner(300, OwnerRole.Agent).InputHolder);
    }
}
