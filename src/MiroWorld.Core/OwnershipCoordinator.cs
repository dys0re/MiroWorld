namespace MiroWorld.Core;

public enum OwnerRole { Agent, Human }

public sealed record ApplicationLease(long Hwnd, int Pid, OwnerRole Owner, DateTimeOffset UpdatedAt);
public sealed record InputLease(OwnerRole Holder, long? FocusedHwnd, DateTimeOffset AcquiredAt);

public sealed class OwnershipCoordinator
{
    private readonly object gate = new();
    private readonly Dictionary<long, ApplicationLease> applications = new();
    private InputLease? input;
    private bool globalHumanTakeover;

    public ApplicationLease? GetApplicationLease(long hwnd, int? expectedPid = null)
    {
        lock (gate)
        {
            if (!applications.TryGetValue(hwnd, out var lease))
                return null;
            return expectedPid is { } pid && lease.Pid != pid ? null : lease;
        }
    }

    public ApplicationLease EnsureWindowLease(long hwnd, int pid, OwnerRole initialOwner = OwnerRole.Agent)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hwnd);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        if (!Enum.IsDefined(initialOwner))
            throw new ArgumentOutOfRangeException(nameof(initialOwner));
        lock (gate)
        {
            if (!applications.TryGetValue(hwnd, out var lease) || lease.Pid != pid)
                applications[hwnd] = lease = new ApplicationLease(hwnd, pid, initialOwner, DateTimeOffset.UtcNow);
            return lease;
        }
    }

    public bool CanExecuteInput(long hwnd, int pid, OwnerRole actor, out string reason)
    {
        lock (gate)
        {
            applications.TryGetValue(hwnd, out var lease);
            var humanInput = globalHumanTakeover || input?.Holder == OwnerRole.Human;
            reason = actor switch
            {
                OwnerRole.Human when lease is null || lease.Pid != pid || lease.Owner != OwnerRole.Human => "The target window is not leased to Human.",
                OwnerRole.Human when !humanInput => "Human does not hold the input lease.",
                OwnerRole.Agent when humanInput => "Human holds the input lease.",
                OwnerRole.Agent when lease is null => "The target window has no application lease.",
                OwnerRole.Agent when lease.Pid != pid => "The target window PID does not match its application lease.",
                OwnerRole.Agent when lease.Owner != OwnerRole.Agent => "The target window is not leased to Agent.",
                OwnerRole.Human or OwnerRole.Agent => string.Empty,
                _ => "Invalid actor."
            };
            return reason.Length == 0;
        }
    }

    public InputLease? CurrentInputLease
    {
        get { lock (gate) return input; }
    }

    public bool IsGlobalHumanTakeover
    {
        get { lock (gate) return globalHumanTakeover; }
    }

    // An explicit assignment by the trusted host can return a Human window to Agent.
    // While globalHumanTakeover is active, no window-level operation may downgrade the Human InputLease.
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
            if (globalHumanTakeover)
            {
                var focused = owner == OwnerRole.Human
                    ? hwnd
                    : (input?.FocusedHwnd == hwnd ? FindRemainingHumanHwnd() : input?.FocusedHwnd);
                input = new InputLease(OwnerRole.Human, focused, now);
                return new SetWindowOwnerResult(hwnd, owner, OwnerRole.Human);
            }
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
            if (holder == OwnerRole.Human)
            {
                globalHumanTakeover = true;
                input = new InputLease(OwnerRole.Human, input?.FocusedHwnd, now);
            }
            else
            {
                globalHumanTakeover = false;
                input = new InputLease(OwnerRole.Agent, null, now);
            }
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
                var remainingHumanHwnd = FindRemainingHumanHwnd();
                if (globalHumanTakeover)
                    input = new InputLease(OwnerRole.Human, remainingHumanHwnd, DateTimeOffset.UtcNow);
                else
                    input = remainingHumanHwnd is { } hwnd
                        ? new InputLease(OwnerRole.Human, hwnd, DateTimeOffset.UtcNow)
                        : null;
            }
        }
    }

    public void ReleaseAllOnDisconnect()
    {
        lock (gate)
        {
            globalHumanTakeover = false;
            applications.Clear();
            input = null;
        }
    }

    private long? FindRemainingHumanHwnd()
    {
        foreach (var lease in applications.Values)
            if (lease.Owner == OwnerRole.Human)
                return lease.Hwnd;
        return null;
    }
}
