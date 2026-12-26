using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;

namespace MiroWorld.Windows;

public sealed unsafe class SharedMemoryFrameChannel : IProjectionFrameTransport
{
    private const int PrefixBytes = 8; // Aligned uint sequence at file offset zero.
    private const int SurfaceDescriptorBytes = 40;
    private const int CursorOffset = 32 + SurfaceDescriptorBytes * ProjectionFrameInfo.MaxSurfaces;
    private const int FrameHeaderBytes = CursorOffset + 16; // X, Y, visible, reserved.
    private const int LegacyWidthOffset = 48 + 16 * FrameInfo.MaxRegionRects;
    private const int Version = 5;
    public const int MaxCapacityBytes = 64 * 1024 * 1024;
    private readonly object gate = new();
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private readonly bool writer;
    private byte* address;

    public string ChannelPath { get; }
    public int CapacityBytes { get; }
    private static string FramesDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MiroWorld.Data", "Frames");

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
            published = default;
            cached[(stable >> 1) & 1] = [];
            *(int*)slot = 0; // Legacy union; width follows the region table.
            *(int*)(slot + LegacyWidthOffset) = info.Width;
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
        if (*(int*)slot != 0 || (uint)count > FrameInfo.MaxRegionRects)
        {
            candidate = default;
            return false;
        }
        candidate = new FrameInfo(*(int*)(slot + LegacyWidthOffset), *(int*)(slot + 4), *(int*)(slot + 8), *(long*)(slot + 16),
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

    private ProjectionFrameInfo published;
    private readonly SlotSurfaceState[][] cached = [[], []];

    private readonly record struct SlotSurfaceState(long Hwnd, int Width, int Height, int Stride, int PixelOffset, ulong ContentVersion)
    {
        public SlotSurfaceState(SurfaceInfo s) : this(s.Hwnd, s.Width, s.Height, s.Stride, s.PixelOffset, s.ContentVersion) { }
    }

    private bool Validate(ReadOnlySpan<SurfaceInfo> surfaces, int payload)
    {
        if (surfaces.Length is < 1 or > ProjectionFrameInfo.MaxSurfaces ||
            surfaces[0].OffsetX != 0 || surfaces[0].OffsetY != 0) return false;
        long end = 0;
        for (var i = 0; i < surfaces.Length; i++)
        {
            var s = surfaces[i];
            if (s.Hwnd == 0 || s.ContentVersion == 0 || s.Width <= 0 || s.Height <= 0 ||
                s.Stride != 4L * s.Width || s.PixelOffset != end) return false;
            for (var j = 0; j < i; j++)
                if (surfaces[j].Hwnd == s.Hwnd) return false;
            end += s.ByteCount;
            if (end > CapacityBytes) return false;
        }
        return end == payload;
    }

    public FrameWriteResult TryWriteProjectionFrame(long timestampTicks, CaptionDragRect caption,
        ReadOnlySpan<CapturedSurface> surfaces, CursorOverlay cursor = default)
    {
        lock (gate)
        {
            if (!writer || address == null || surfaces.Length is < 1 or > ProjectionFrameInfo.MaxSurfaces)
                return FrameWriteResult.Failed;
            var descriptors = new SurfaceInfo[surfaces.Length];
            long payload = 0;
            for (var i = 0; i < surfaces.Length; i++)
            {
                var s = surfaces[i];
                if (s.Pixels == 0) return FrameWriteResult.Failed;
                descriptors[i] = new(s.Hwnd, s.OffsetX, s.OffsetY, s.Width, s.Height, s.Stride, (int)payload, s.ContentVersion);
                payload += descriptors[i].ByteCount;
                if (payload < 0 || payload > CapacityBytes) return FrameWriteResult.Failed;
            }
            if (!Validate(descriptors, (int)payload)) return FrameWriteResult.Failed;
            if (published.Caption == caption && published.Cursor == cursor && descriptors.AsSpan().SequenceEqual(published.Surfaces))
                return FrameWriteResult.Unchanged;

            var states = Array.ConvertAll(descriptors, s => new SlotSurfaceState(s));
            ref var sequence = ref *(int*)address;
            var stable = unchecked((uint)Interlocked.Increment(ref sequence) + 1);
            var slot = Slot(stable);
            var index = (stable >> 1) & 1;
            var previous = cached[index];
            new Span<byte>(slot, FrameHeaderBytes).Clear();
            *(int*)slot = descriptors.Length;
            *(int*)(slot + 4) = (int)payload;
            *(long*)(slot + 8) = timestampTicks;
            *(CaptionDragRect*)(slot + 16) = caption;
            descriptors.CopyTo(new Span<SurfaceInfo>(slot + 32, descriptors.Length));
            *(int*)(slot + CursorOffset) = cursor.X;
            *(int*)(slot + CursorOffset + 4) = cursor.Y;
            *(int*)(slot + CursorOffset + 8) = cursor.Visible ? 1 : 0;
            for (var i = 0; i < descriptors.Length; i++)
            {
                var s = descriptors[i];
                // A reordered descriptor can still reuse bytes at the same offset.
                if (Array.IndexOf(previous, states[i]) >= 0) continue;
                new ReadOnlySpan<byte>((void*)surfaces[i].Pixels, (int)s.ByteCount)
                    .CopyTo(new Span<byte>(slot + FrameHeaderBytes + s.PixelOffset, (int)s.ByteCount));
            }
            cached[index] = states;
            published = new(timestampTicks, caption, descriptors, (int)payload, cursor);
            Interlocked.Increment(ref sequence);
            return FrameWriteResult.Published;
        }
    }

    public bool TryReadProjectionFrame(ref byte[] scratch, out ProjectionFrameInfo frame, ref uint? lastSequence,
        IReadOnlyDictionary<long, ulong>? appliedVersions = null)
    {
        frame = default;
        lock (gate)
        {
            if (address == null) return false;
            ref var sequence = ref *(uint*)address;
            var before = Volatile.Read(ref sequence);
            if ((before & 1) != 0 || lastSequence == before) return false;
            var slot = Slot(before);
            var count = *(int*)slot;
            if (count is < 1 or > ProjectionFrameInfo.MaxSurfaces) return false;
            var payload = *(int*)(slot + 4);
            var descriptors = new ReadOnlySpan<SurfaceInfo>(slot + 32, count).ToArray();
            if (!Validate(descriptors, payload)) return false;
            var cursor = new CursorOverlay(*(int*)(slot + CursorOffset), *(int*)(slot + CursorOffset + 4),
                *(int*)(slot + CursorOffset + 8) != 0);
            var candidate = new ProjectionFrameInfo(*(long*)(slot + 8), *(CaptionDragRect*)(slot + 16), descriptors, payload, cursor);
            if (scratch.Length < payload) scratch = new byte[payload];
            foreach (var s in descriptors)
            {
                if (appliedVersions != null && appliedVersions.TryGetValue(s.Hwnd, out var version) && version == s.ContentVersion)
                    continue;
                new ReadOnlySpan<byte>(slot + FrameHeaderBytes + s.PixelOffset, (int)s.ByteCount)
                    .CopyTo(scratch.AsSpan(s.PixelOffset));
            }
            Thread.MemoryBarrier();
            if (Volatile.Read(ref sequence) != before) return false;
            lastSequence = before;
            frame = candidate;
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
