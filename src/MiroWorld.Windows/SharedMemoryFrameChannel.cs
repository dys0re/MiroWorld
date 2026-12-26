using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;

namespace MiroWorld.Windows;

public sealed unsafe class SharedMemoryFrameChannel : IFrameTransport
{
    private const int PrefixBytes = 8; // Aligned uint sequence at file offset zero.
    private const int FrameHeaderBytes = 304;
    private const int Version = 3;
    public const int MaxCapacityBytes = 64 * 1024 * 1024;
    private readonly object gate = new();
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private readonly bool writer;
    private byte* address;

    public string ChannelPath { get; }
    public int CapacityBytes { get; }
    private static string FramesDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MiroWorld", "Frames");

    private SharedMemoryFrameChannel(FileStream file, string path, int capacity, bool writer)
    {
        ChannelPath = path;
        CapacityBytes = capacity;
        this.writer = writer;
        var access = writer ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read;
        var length = PrefixBytes + 2 * SlotSize(capacity);
        if (writer)
        {
            file.SetLength(length);
            file.Position = 4;
            file.Write(BitConverter.GetBytes(Version));
        }
        else if (file.Length != length)
            throw new InvalidDataException("Frame channel length does not match capacity.");
        else
        {
            file.Position = 4;
            Span<byte> version = stackalloc byte[4];
            file.ReadExactly(version);
            if (BitConverter.ToInt32(version) != Version)
                throw new InvalidDataException("Unsupported frame channel version.");
        }
        mapping = MemoryMappedFile.CreateFromFile(file, mapName: null, length, access, HandleInheritability.None, leaveOpen: false);
        try
        {
            view = mapping.CreateViewAccessor(0, length, access);
            try { view.SafeMemoryMappedViewHandle.AcquirePointer(ref address); }
            catch { view.Dispose(); throw; }
            address += view.PointerOffset;
        }
        catch { mapping.Dispose(); throw; }
    }

    public static SharedMemoryFrameChannel CreateWriter(int capacityBytes)
    {
        ValidateCapacity(capacityBytes);
        var directory = Directory.CreateDirectory(FramesDirectory);
        var path = Path.Combine(directory.FullName, $"{Guid.NewGuid():N}.shm");
        var sid = WtsChildSessionService.CurrentUser;
        var security = new FileSecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
            AccessControlType.Allow));
        // Apply the DACL at creation, not after opening an inherited-permission file.
        var file = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.DeleteOnClose, security);
        try { return new SharedMemoryFrameChannel(file, path, capacityBytes, writer: true); }
        catch { file.Dispose(); throw; }
    }

    public static SharedMemoryFrameChannel OpenReader(string path, int capacityBytes)
    {
        ValidateCapacity(capacityBytes);
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath), FramesDirectory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(fullPath), ".shm", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(fullPath), "N", out _))
            throw new ArgumentException("Not a MiroWorld frame channel path.", nameof(path));
        var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try { return new SharedMemoryFrameChannel(file, fullPath, capacityBytes, writer: false); }
        catch { file.Dispose(); throw; }
    }

    public bool TryWriteFrame(FrameInfo info, ReadOnlySpan<byte> pixels) =>
        Write(info, pixels, false) == FrameWriteResult.Published;

    public FrameWriteResult TryWriteChangedFrame(FrameInfo info, ReadOnlySpan<byte> pixels) => Write(info, pixels, true);

    private FrameWriteResult Write(FrameInfo info, ReadOnlySpan<byte> pixels, bool compare)
    {
        lock (gate)
        {
            if (!writer || address == null || !info.TryGetByteCount(CapacityBytes, out var length) || pixels.Length != length)
                return FrameWriteResult.Failed;
            ref var sequence = ref *(int*)address;
            if (compare && sequence != 0)
            {
                var current = Slot((uint)sequence);
                if (TryReadHeader(current, out var previous) &&
                    (previous with { TimestampTicks = info.TimestampTicks, Regions = info.Regions }) == info &&
                    FrameInfo.RegionsEqual(previous.Regions, info.Regions) &&
                    pixels.SequenceEqual(new ReadOnlySpan<byte>(current + FrameHeaderBytes, length)))
                    return FrameWriteResult.Unchanged;
            }
            // Full-fence the odd marker before touching the slot and the even marker after it.
            var stable = unchecked((uint)Interlocked.Increment(ref sequence) + 1);
            var slot = Slot(stable);
            *(int*)slot = info.Width;
            *(int*)(slot + 4) = info.Height;
            *(int*)(slot + 8) = info.Stride;
            *(long*)(slot + 16) = info.TimestampTicks;
            *(int*)(slot + 24) = info.AnchorOffsetX;
            *(int*)(slot + 28) = info.AnchorOffsetY;
            *(int*)(slot + 32) = info.Caption.X;
            *(int*)(slot + 36) = info.Caption.Y;
            *(int*)(slot + 40) = info.Caption.Width;
            *(int*)(slot + 44) = info.Caption.Height;
            *(int*)(slot + 12) = info.Regions?.Length ?? 0;
            info.Regions.AsSpan().CopyTo(new Span<RegionRect>(slot + 48, FrameInfo.MaxRegionRects));
            pixels.CopyTo(new Span<byte>(slot + FrameHeaderBytes, length));
            Interlocked.Increment(ref sequence);
            return FrameWriteResult.Published;
        }
    }

    private static bool TryReadHeader(byte* slot, out FrameInfo candidate)
    {
        var count = *(int*)(slot + 12);
        if ((uint)count > FrameInfo.MaxRegionRects)
        {
            candidate = default;
            return false;
        }
        candidate = new FrameInfo(*(int*)slot, *(int*)(slot + 4), *(int*)(slot + 8), *(long*)(slot + 16),
            *(int*)(slot + 24), *(int*)(slot + 28),
            new CaptionDragRect(*(int*)(slot + 32), *(int*)(slot + 36), *(int*)(slot + 40), *(int*)(slot + 44)),
            count == 0 ? null : new ReadOnlySpan<RegionRect>(slot + 48, count).ToArray());
        return true;
    }

    public bool TryReadFrame(ref byte[] scratch, out FrameInfo info, ref uint? lastSequence)
    {
        info = default;
        lock (gate)
        {
            if (address == null)
                return false;
            ref var sequence = ref *(uint*)address;
            var before = Volatile.Read(ref sequence);
            if ((before & 1) != 0 || lastSequence == before)
                return false;
            var slot = Slot(before);
            if (!TryReadHeader(slot, out var candidate) || !candidate.TryGetByteCount(CapacityBytes, out var length))
                return false; // Also rejects the initial all-zero header.
            if (scratch.Length < length)
                scratch = new byte[length];
            new ReadOnlySpan<byte>(slot + FrameHeaderBytes, length).CopyTo(scratch);
            Thread.MemoryBarrier();
            if (Volatile.Read(ref sequence) != before)
                return false;
            lastSequence = before;
            info = candidate;
            return true;
        }
    }

    private byte* Slot(uint stableSequence) => address + PrefixBytes + ((stableSequence >> 1) & 1) * SlotSize(CapacityBytes);
    private static long SlotSize(int capacity) => (FrameHeaderBytes + (long)capacity + 7) & ~7L;
    private static void ValidateCapacity(int value)
    {
        if (value is < 1 or > MaxCapacityBytes)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (address == null)
                return;
            address = null;
            view.SafeMemoryMappedViewHandle.ReleasePointer();
            view.Dispose();
            mapping.Dispose(); // Writer's DeleteOnClose also covers process termination.
            if (writer)
            {
                try { File.Delete(ChannelPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
