namespace MiroWorld.Core;

public enum OwnerRole { Agent, Human }

public sealed record ApplicationLease(long Hwnd, OwnerRole Owner, DateTimeOffset UpdatedAt);
public sealed record InputLease(OwnerRole Holder, long? FocusedHwnd, DateTimeOffset AcquiredAt);

public sealed class OwnershipCoordinator
{
    private readonly object gate = new();
    private readonly Dictionary<long, ApplicationLease> applications = new();
    private InputLease? input;

    public ApplicationLease? GetApplicationLease(long hwnd)
    {
        lock (gate) return applications.GetValueOrDefault(hwnd);
    }

    public InputLease? CurrentInputLease
    {
        get { lock (gate) return input; }
    }

    // An explicit assignment by the trusted host can return a Human window to Agent.
    // Returning a different window cannot steal the global input lease from Human.
    public SetWindowOwnerResult SetWindowOwner(long hwnd, OwnerRole owner)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hwnd);
        if (!Enum.IsDefined(owner))
            throw new ArgumentOutOfRangeException(nameof(owner));
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!applications.TryGetValue(hwnd, out var lease) || lease.Owner != owner)
                applications[hwnd] = new ApplicationLease(hwnd, owner, now);
            if ((owner == OwnerRole.Human || input?.Holder != OwnerRole.Human || input.FocusedHwnd == hwnd) &&
                (input?.Holder != owner || input.FocusedHwnd != hwnd))
                input = new InputLease(owner, hwnd, now);
            return new SetWindowOwnerResult(hwnd, owner, input!.Holder);
        }
    }

    public void ReleaseAllOnDisconnect()
    {
        lock (gate)
        {
            applications.Clear();
            input = null;
        }
    }
}
