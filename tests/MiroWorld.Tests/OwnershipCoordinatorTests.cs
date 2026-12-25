using MiroWorld.Core;

namespace MiroWorld.Tests;

public sealed partial class OwnershipCoordinatorTests
{
    [Fact]
    public async Task ConcurrentAssignmentsLeaveOneOwnerPerWindowAndKeepOtherWindowsIndependent()
    {
        var coordinator = new OwnershipCoordinator();
        coordinator.SetWindowOwner(200, 2000, OwnerRole.Human);
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() =>
            coordinator.SetWindowOwner(100, 1000, i % 2 == 0 ? OwnerRole.Agent : OwnerRole.Human))));
        var final = coordinator.SetWindowOwner(100, 1000, OwnerRole.Agent);
        Assert.Equal(final.Owner, coordinator.GetApplicationLease(100, 1000)!.Owner);
        Assert.Equal(100L, coordinator.GetApplicationLease(100, 1000)!.Hwnd);
        Assert.Equal(OwnerRole.Human, coordinator.GetApplicationLease(200, 2000)!.Owner);
    }

    [Fact]
    public void HumanPreemptsGlobalInputAndOnlyReturningFocusedWindowReleasesItToAgent()
    {
        var coordinator = new OwnershipCoordinator();
        Assert.Equal(OwnerRole.Agent, coordinator.SetWindowOwner(100, 1000, OwnerRole.Agent).InputHolder);
        Assert.Equal(100L, coordinator.CurrentInputLease!.FocusedHwnd);
        Assert.Equal(OwnerRole.Human, coordinator.SetWindowOwner(200, 2000, OwnerRole.Human).InputHolder);
        Assert.Equal(200L, coordinator.CurrentInputLease!.FocusedHwnd);
        Assert.Equal(OwnerRole.Agent, coordinator.GetApplicationLease(100, 1000)!.Owner);
        Assert.Equal(OwnerRole.Human, coordinator.SetWindowOwner(100, 1000, OwnerRole.Agent).InputHolder);
        coordinator.SetWindowOwner(300, 3000, OwnerRole.Human);
        Assert.Equal(300L, coordinator.CurrentInputLease!.FocusedHwnd);
        Assert.Equal(OwnerRole.Human, coordinator.SetWindowOwner(200, 2000, OwnerRole.Agent).InputHolder);
        Assert.Equal(OwnerRole.Agent, coordinator.SetWindowOwner(300, 3000, OwnerRole.Agent).InputHolder);
    }

    [Fact]
    public void ReconcileReclaimsDestroyedWindowsAndPreventsHwndReuseInheritance()
    {
        var coordinator = new OwnershipCoordinator();
        coordinator.SetWindowOwner(100, 1000, OwnerRole.Human);
        Assert.Null(coordinator.GetApplicationLease(100, expectedPid: 9999));

        // HWND 100 reused by PID 9999 -> old lease must be reclaimed and InputLease released.
        coordinator.ReconcileLiveWindows(new Dictionary<long, int> { [100] = 9999 });
        Assert.Null(coordinator.GetApplicationLease(100));
        Assert.Null(coordinator.CurrentInputLease);

        // Two Human windows: destroying the focused one hands InputLease to remaining Human window.
        coordinator.SetWindowOwner(100, 9999, OwnerRole.Human);
        coordinator.SetWindowOwner(200, 2000, OwnerRole.Human);
        Assert.Equal(200L, coordinator.CurrentInputLease!.FocusedHwnd);
        coordinator.ReconcileLiveWindows(new Dictionary<long, int> { [100] = 9999 });
        Assert.Null(coordinator.GetApplicationLease(200));
        Assert.Equal(OwnerRole.Human, coordinator.CurrentInputLease!.Holder);
        Assert.Equal(100L, coordinator.CurrentInputLease!.FocusedHwnd);

        // Destroying last Human window releases InputLease completely.
        coordinator.ReconcileLiveWindows(new Dictionary<long, int>());
        Assert.Null(coordinator.CurrentInputLease);
    }

    [Fact]
    public void GlobalInputOwnerArbitrationSupportsHumanPreemptionAndRelease()
    {
        var coordinator = new OwnershipCoordinator();
        coordinator.SetWindowOwner(100, 1000, OwnerRole.Agent);
        Assert.Equal(OwnerRole.Human, coordinator.SetInputOwner(OwnerRole.Human).InputHolder);
        Assert.True(coordinator.IsGlobalHumanTakeover);
        Assert.Equal(OwnerRole.Human, coordinator.CurrentInputLease!.Holder);

        // Window-level return or destruction must NOT downgrade or clear global Human takeover.
        Assert.Equal(OwnerRole.Human, coordinator.SetWindowOwner(100, 1000, OwnerRole.Agent).InputHolder);
        Assert.Equal(OwnerRole.Human, coordinator.CurrentInputLease!.Holder);
        coordinator.ReconcileLiveWindows(new Dictionary<long, int>());
        Assert.NotNull(coordinator.CurrentInputLease);
        Assert.Equal(OwnerRole.Human, coordinator.CurrentInputLease!.Holder);
        Assert.Null(coordinator.CurrentInputLease!.FocusedHwnd);

        // Only explicit global release returns input to Agent.
        Assert.Equal(OwnerRole.Agent, coordinator.SetInputOwner(OwnerRole.Agent).InputHolder);
        Assert.False(coordinator.IsGlobalHumanTakeover);
        Assert.Equal(OwnerRole.Agent, coordinator.CurrentInputLease!.Holder);
    }

    [Fact]
    public void DisconnectClearsAllWindowAndInputLeases()
    {
        var coordinator = new OwnershipCoordinator();
        coordinator.SetWindowOwner(100, 1000, OwnerRole.Agent);
        coordinator.SetWindowOwner(200, 2000, OwnerRole.Human);
        coordinator.ReleaseAllOnDisconnect();
        coordinator.ReleaseAllOnDisconnect();
        Assert.Null(coordinator.GetApplicationLease(100));
        Assert.Null(coordinator.GetApplicationLease(200));
        Assert.Null(coordinator.CurrentInputLease);
        Assert.Equal(OwnerRole.Agent, coordinator.SetWindowOwner(300, 3000, OwnerRole.Agent).InputHolder);
    }
}
