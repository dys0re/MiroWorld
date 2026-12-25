using MiroWorld.Core;

namespace MiroWorld.Tests;

public sealed partial class OwnershipCoordinatorTests
{
    [Fact]
    public void InputRequiresWindowAndInputLeasesAndSwitchesImmediately()
    {
        var coordinator = new OwnershipCoordinator();
        Check(1, 10, OwnerRole.Agent, true);
        Check(1, 10, OwnerRole.Human, false);
        coordinator.SetWindowOwner(1, 10, OwnerRole.Human);
        Check(1, 10, OwnerRole.Human, true);
        Check(1, 11, OwnerRole.Human, false);
        Check(1, 10, OwnerRole.Agent, false);
        Check(2, 20, OwnerRole.Agent, false);

        coordinator.SetInputOwner(OwnerRole.Agent);
        Check(1, 10, OwnerRole.Human, false);
        Check(1, 10, OwnerRole.Agent, false);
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
        Assert.True(coordinator.CanExecuteInput(1, 11, OwnerRole.Agent, out _));
    }
}
