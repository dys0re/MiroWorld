namespace MiroWorld.Core;

public enum OwnerRole { Agent, Human }

public sealed record ApplicationLease(long Hwnd, int Pid, OwnerRole Owner, DateTimeOffset UpdatedAt);
public sealed record InputLease(OwnerRole Holder, long? FocusedHwnd, DateTimeOffset AcquiredAt);

public sealed class OwnershipCoordinator
{
    private readonly object gate = new();
    private readonly Dictionary<long, ApplicationLease> applications = new();
    private InputLease? input;

    public ApplicationLease? GetApplicationLease(long hwnd, int? expectedPid = null)
    {
        lock (gate)
        {
            if (!applications.TryGetValue(hwnd, out var lease))
                return null;
            return expectedPid is { } pid && lease.Pid != pid ? null : lease;
        }
    }

    public InputLease? CurrentInputLease
    {
        get { lock (gate) return input; }
    }

    // An explicit assignment by the trusted host can return a Human window to Agent.
    // Returning a different window cannot steal the global input lease from Human.
    public SetWindowOwnerResult SetWindowOwner(long hwnd, int pid, OwnerRole owner)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hwnd);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        if (!Enum.IsDefined(owner))
            throw new ArgumentOutOfRangeException(nameof(owner));
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!applications.TryGetValue(hwnd, out var lease) || lease.Pid != pid || lease.Owner != owner)
                applications[hwnd] = new ApplicationLease(hwnd, pid, owner, now);
            if ((owner == OwnerRole.Human || input?.Holder != OwnerRole.Human || input.FocusedHwnd == hwnd) &&
                (input?.Holder != owner || input.FocusedHwnd != hwnd))
                input = new InputLease(owner, hwnd, now);
            return new SetWindowOwnerResult(hwnd, owner, input!.Holder);
        }
    }

    // Unified global input arbitration (e.g. RDP Take Over / Release). Human always preempts.
    public SetInputOwnerResult SetInputOwner(OwnerRole holder)
    {
        if (!Enum.IsDefined(holder))
            throw new ArgumentOutOfRangeException(nameof(holder));
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            input = holder == OwnerRole.Human
                ? new InputLease(OwnerRole.Human, input?.FocusedHwnd, now)
                : new InputLease(OwnerRole.Agent, null, now);
            return new SetInputOwnerResult(input.Holder);
        }
    }

    // Reclaims leases for destroyed windows or reused HWNDs whose PID changed, and releases stale InputLease.
    public void ReconcileLiveWindows(IReadOnlyDictionary<long, int> liveWindows)
    {
        ArgumentNullException.ThrowIfNull(liveWindows);
        lock (gate)
        {
            List<long>? stale = null;
            foreach (var (hwnd, lease) in applications)
            {
                if (!liveWindows.TryGetValue(hwnd, out var livePid) || livePid != lease.Pid)
                    (stale ??= []).Add(hwnd);
            }
            if (stale is not null)
            {
                foreach (var hwnd in stale)
                    applications.Remove(hwnd);
            }
            if (input?.FocusedHwnd is { } focusedHwnd &&
                (!liveWindows.TryGetValue(focusedHwnd, out var focusedPid) ||
                 (applications.TryGetValue(focusedHwnd, out var focusedLease) && focusedLease.Pid != focusedPid) ||
                 (stale?.Contains(focusedHwnd) ?? false)))
            {
                ApplicationLease? remainingHuman = null;
                foreach (var lease in applications.Values)
                {
                    if (lease.Owner == OwnerRole.Human)
                    {
                        remainingHuman = lease;
                        break;
                    }
                }
                input = remainingHuman is not null
                    ? new InputLease(OwnerRole.Human, remainingHuman.Hwnd, DateTimeOffset.UtcNow)
                    : null;
            }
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
