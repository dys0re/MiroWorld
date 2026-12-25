using MiroWorld.Core;

namespace MiroWorld.Tests;

public sealed partial class OwnershipCoordinatorTests
{
    [Fact]
    public void InputRequiresWindowAndInputLeasesAndSwitchesImmediately()
    {
        var coordinator = new OwnershipCoordinator();
        Assert.False(coordinator.CanExecuteInput(1, 10, OwnerRole.Agent, out var missingLease));
        Assert.Contains("no application lease", missingLease);
        coordinator.EnsureWindowLease(1, 10);
        Assert.Null(coordinator.CurrentInputLease);
        Check(1, 10, OwnerRole.Agent, true);
        Assert.False(coordinator.CanExecuteInput(1, 11, OwnerRole.Agent, out var mismatchedPid));
        Assert.Contains("PID", mismatchedPid);
        Check(1, 10, OwnerRole.Human, false);
        coordinator.SetWindowOwner(1, 10, OwnerRole.Human);
        Check(1, 10, OwnerRole.Human, true);
        Check(1, 11, OwnerRole.Human, false);
        Check(1, 10, OwnerRole.Agent, false);
        Check(2, 20, OwnerRole.Agent, false);

        coordinator.SetInputOwner(OwnerRole.Agent);
        Check(1, 10, OwnerRole.Human, false);
        Check(1, 10, OwnerRole.Agent, false);
        Check(2, 20, OwnerRole.Agent, false);
        coordinator.SetWindowOwner(2, 20, OwnerRole.Agent);
        Check(2, 20, OwnerRole.Agent, true);
        coordinator.SetWindowOwner(1, 10, OwnerRole.Agent);
        Check(1, 10, OwnerRole.Agent, true);
        Check(1, 10, OwnerRole.Human, false);
        Check(1, 10, (OwnerRole)27, false);

        void Check(long hwnd, int pid, OwnerRole role, bool allowed)
        {
            Assert.Equal(allowed, coordinator.CanExecuteInput(hwnd, pid, role, out var reason));
            Assert.Equal(allowed, string.IsNullOrWhiteSpace(reason));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnsureWindowLeasePreservesHumanInputAndExistingWindowOwner(bool globalTakeover)
    {
        var coordinator = new OwnershipCoordinator();
        coordinator.SetWindowOwner(1, 10, OwnerRole.Human);
        if (globalTakeover)
            coordinator.SetInputOwner(OwnerRole.Human);
        var input = coordinator.CurrentInputLease;
        var human = coordinator.GetApplicationLease(1, 10);

        Assert.Same(human, coordinator.EnsureWindowLease(1, 10));
        Assert.Equal(OwnerRole.Agent, coordinator.EnsureWindowLease(2, 20).Owner);
        Assert.False(coordinator.CanExecuteInput(2, 20, OwnerRole.Agent, out _));
        var replacement = coordinator.EnsureWindowLease(1, 11);
        Assert.Equal((1L, 11, OwnerRole.Agent), (replacement.Hwnd, replacement.Pid, replacement.Owner));
        Assert.Null(coordinator.GetApplicationLease(1, 10));
        Assert.Same(input, coordinator.CurrentInputLease);
        Assert.Equal(globalTakeover, coordinator.IsGlobalHumanTakeover);
    }

    [Fact]
    public void GlobalTakeoverBlocksAgentWithoutGrantingUnleasedHumanWindows()
    {
        var coordinator = new OwnershipCoordinator();
        coordinator.SetWindowOwner(1, 10, OwnerRole.Human);
        coordinator.SetInputOwner(OwnerRole.Human);
        Assert.True(coordinator.CanExecuteInput(1, 10, OwnerRole.Human, out _));
        Assert.False(coordinator.CanExecuteInput(2, 20, OwnerRole.Human, out _));
        Assert.False(coordinator.CanExecuteInput(2, 20, OwnerRole.Agent, out _));
        coordinator.ReconcileLiveWindows(new Dictionary<long, int> { [1] = 11 });
        Assert.False(coordinator.CanExecuteInput(1, 11, OwnerRole.Human, out _));
        Assert.False(coordinator.CanExecuteInput(1, 11, OwnerRole.Agent, out _));
        coordinator.SetInputOwner(OwnerRole.Agent);
        Assert.False(coordinator.CanExecuteInput(1, 11, OwnerRole.Agent, out _));
        coordinator.EnsureWindowLease(1, 11);
        Assert.True(coordinator.CanExecuteInput(1, 11, OwnerRole.Agent, out _));
    }
}
