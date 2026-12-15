using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// Diagnostic for the memory probe (<see cref="MemoryProbeDriver"/>, command <c>native</c>), Windows
/// only: splits the process's committed private memory into the GC heap, the native heaps (what
/// malloc/new hand out: Skia's decoded pictures and caches, LibVLC, the CRT) and the rest (direct
/// VirtualAlloc: the GPU driver, the JIT, thread stacks), and names the largest blocks of each, so
/// growth that the managed heap does not explain gets an owner. Walks every heap under its lock:
/// tens of milliseconds, only when asked.
/// </summary>
internal static class NativeMemorySplit
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessHeapEntry
    {
        public IntPtr Data;
        public uint Size;
        public byte Overhead;
        public byte RegionIndex;
        public ushort Flags;
        public uint CommittedSize;
        public uint UncommittedSize;
        public IntPtr FirstBlock;
        public IntPtr LastBlock;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State, Protect, Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessHeaps(uint count, IntPtr[] heaps);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool HeapWalk(IntPtr heap, ref ProcessHeapEntry entry);

    [DllImport("kernel32.dll")]
    private static extern bool HeapLock(IntPtr heap);

    [DllImport("kernel32.dll")]
    private static extern bool HeapUnlock(IntPtr heap);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation info, IntPtr length);

    private const ushort HeapRegion = 0x0001, HeapBusy = 0x0004;
    private const uint MemCommit = 0x1000, MemPrivate = 0x20000;

    public static string Describe()
    {
        if (!OperatingSystem.IsWindows()) return "native=windows-only";
        // Committed private memory by allocation (one VirtualAlloc reservation each).
        var allocations = new Dictionary<long, long>();
        long address = 0;
        var mbiSize = (IntPtr)Marshal.SizeOf<MemoryBasicInformation>();
        while (VirtualQuery((IntPtr)address, out var mbi, mbiSize) != IntPtr.Zero)
        {
            var size = mbi.RegionSize.ToInt64();
            if (mbi.State == MemCommit && mbi.Type == MemPrivate)
            {
                var b = mbi.AllocationBase.ToInt64();
                allocations[b] = allocations.GetValueOrDefault(b) + size;
            }
            address = mbi.BaseAddress.ToInt64() + size;
            if (address <= 0) break;
        }
        var bases = allocations.Keys.OrderBy(k => k).ToArray();
        long Owner(long p)
        {
            var i = Array.BinarySearch(bases, p);
            if (i < 0) i = ~i - 1;
            return i >= 0 ? bases[i] : -1;
        }

        // The heaps: busy bytes, blocks, the largest blocks, and which allocations they live in.
        var heaps = new IntPtr[256];
        var heapCount = (int)Math.Min(GetProcessHeaps((uint)heaps.Length, heaps), (uint)heaps.Length);
        var heapOwned = new HashSet<long>();
        long busy = 0, blocks = 0, bigBusy = 0;
        var big = new List<long>();
        for (var h = 0; h < heapCount; h++)
        {
            if (!HeapLock(heaps[h])) continue;
            try
            {
                var e = new ProcessHeapEntry();
                while (HeapWalk(heaps[h], ref e))
                {
                    var data = e.Data.ToInt64();
                    if ((e.Flags & HeapRegion) != 0)
                    {
                        heapOwned.Add(Owner(data));
                        continue;
                    }
                    if ((e.Flags & HeapBusy) == 0) continue;
                    busy += e.Size;
                    blocks++;
                    if (e.Size >= 1 << 20)
                    {
                        bigBusy += e.Size;
                        big.Add(e.Size);
                    }
                    // Large blocks are allocations of their own, outside any region.
                    heapOwned.Add(Owner(data));
                }
            }
            finally
            {
                HeapUnlock(heaps[h]);
            }
        }

        var gc = GC.GetGCMemoryInfo(GCKind.Any);
        long total = 0, inHeaps = 0;
        var rest = new List<long>();
        foreach (var (b, size) in allocations)
        {
            total += size;
            if (heapOwned.Contains(b)) inHeaps += size;
            else rest.Add(size);
        }
        rest.Sort((x, y) => y.CompareTo(x));
        big.Sort((x, y) => y.CompareTo(x));
        static string Mb(long v) => (v / 1048576.0).ToString("F1", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"nativePrivMB={Mb(total)} gcCommitMB={Mb(gc.TotalCommittedBytes)} heapsCommitMB={Mb(inHeaps)} heapBusyMB={Mb(busy)} heapBlocks={blocks} heaps={heapCount} " +
            $"heapBigMB={Mb(bigBusy)} heapBig={big.Count} otherMB={Mb(total - inHeaps)} " +
            $"skiaCacheMB={Mb(SkiaSharp.SKGraphics.GetResourceCacheTotalBytesUsed())} skiaFontMB={Mb(SkiaSharp.SKGraphics.GetFontCacheUsed())}");
        sb.Append(" heapTop=").Append(string.Join('/', big.Take(16).Select(v => Mb(v))));
        sb.Append(" otherTop=").Append(string.Join('/', rest.Take(16).Select(v => Mb(v))));
        return sb.ToString();
    }
}
