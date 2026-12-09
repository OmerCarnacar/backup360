using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Backup360.Core;

/// <summary>Bir ölçüm anı. Bilinmeyen değer -1'dir (ör. GPU sayacı olmayan sunucu).</summary>
public sealed record ResourceSample(DateTime At, double Cpu, double Own, double Gpu, double Memory, double DiskMbps);

/// <summary>
/// Çalışma süresince sistemin ve Backup360'ın kaynak kullanımını ölçer: sistem CPU'su, Backup360 ile başlattığı
/// araçların (7-Zip, WinRAR...) CPU payı, GPU, bellek ve disk hızı. Ek paket gerektirmez; Windows API'leri
/// ve performans sayaçları (PDH) okunur, hiçbir ayar değiştirilmez.
/// </summary>
public sealed class ResourceMonitor : IDisposable
{
    /// <summary>Bu eşiğin üstü "aşırı" sayılır; kısa sıçramalar sayılmasın diye art arda <see cref="ExcessSamples"/> ölçüm gerekir.</summary>
    public const double ExcessPercent = 90;
    public const int ExcessSamples = 3;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>Backup360'ın başlattığı araç süreçleri: CPU payları Backup360'a eklenir.</summary>
    private static readonly ConcurrentDictionary<int, Process> Children = new();

    public static void Track(Process p)
    {
        try { Children[p.Id] = p; } catch (InvalidOperationException) { }
    }

    /// <summary>Zorla durdurmada çalışan araç süreçlerini (7-Zip, WinRAR, dökümcüler) alt süreçleriyle sonlandırır.</summary>
    public static void KillChildren()
    {
        foreach (var p in Children.Values)
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    private readonly Timer _timer;
    private readonly Action<ResourceSample> _sampled;
    private readonly object _gate = new();
    private readonly List<ResourceSample> _samples = new();
    private readonly Pdh? _pdh;
    private (long Idle, long Total) _system;
    private readonly Dictionary<int, TimeSpan> _cpuTimes = new();
    private long _lastTick;
    private bool _disposed;

    public ResourceMonitor(Action<ResourceSample> sampled)
    {
        _sampled = sampled;
        _pdh = Pdh.TryOpen();
        _system = SystemTimes();
        _lastTick = Stopwatch.GetTimestamp();
        OwnCpu();
        _timer = new Timer(_ => Sample(), null, Interval, Interval);
    }

    public IReadOnlyList<ResourceSample> Samples
    {
        get { lock (_gate) return _samples.ToList(); }
    }

    private void Sample()
    {
        try
        {
            ResourceSample s;
            lock (_gate)
            {
                if (_disposed) return;
                var now = SystemTimes();
                var total = now.Total - _system.Total;
                var cpu = total > 0 ? Math.Clamp(100.0 * (total - (now.Idle - _system.Idle)) / total, 0, 100) : -1;
                _system = now;
                var (gpu, disk) = _pdh?.Read() ?? (-1, -1);
                s = new ResourceSample(DateTime.Now, Math.Round(cpu, 1), Math.Round(OwnCpu(), 1), Math.Round(gpu, 1), MemoryLoad(), Math.Round(disk, 1));
                _samples.Add(s);
            }
            _sampled(s);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException) { }
    }

    /// <summary>Backup360 ve araçlarının son ölçümden beri kullandığı CPU, tüm çekirdeklerin yüzdesi olarak.</summary>
    private double OwnCpu()
    {
        var tick = Stopwatch.GetTimestamp();
        var wall = Stopwatch.GetElapsedTime(_lastTick, tick);
        _lastTick = tick;
        var used = TimeSpan.Zero;
        void Add(int pid, Func<TimeSpan> read)
        {
            try
            {
                var t = read();
                if (_cpuTimes.TryGetValue(pid, out var before) && t >= before) used += t - before;
                _cpuTimes[pid] = t;
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { }
        }
        using (var self = Process.GetCurrentProcess()) Add(self.Id, () => self.TotalProcessorTime);
        foreach (var (pid, p) in Children)
        {
            bool exited;
            try { exited = p.HasExited; } catch (InvalidOperationException) { exited = true; }
            if (exited) { Children.TryRemove(pid, out _); _cpuTimes.Remove(pid); continue; }
            Add(pid, () => p.TotalProcessorTime);
        }
        var capacity = wall.TotalMilliseconds * Environment.ProcessorCount;
        return capacity > 0 ? Math.Clamp(100 * used.TotalMilliseconds / capacity, 0, 100) : 0;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _timer.Dispose();
        _pdh?.Dispose();
    }

    // ---- Değerlendirme -------------------------------------------------------------------------

    /// <summary>Aşırı kullanım dönemi: hangi kaynak, ne zaman başladı, en çok kaç.</summary>
    public sealed record Episode(string Resource, DateTime Start, DateTime End, double Peak);

    /// <summary>Art arda en az <see cref="ExcessSamples"/> ölçüm eşiğin üstünde kalan dönemler.</summary>
    public static List<Episode> Episodes(IReadOnlyList<ResourceSample> samples)
    {
        var found = new List<Episode>();
        foreach (var (name, pick) in Resources)
        {
            var run = new List<ResourceSample>();
            void Close()
            {
                if (run.Count >= ExcessSamples) found.Add(new Episode(name, run[0].At, run[^1].At, run.Max(pick)));
                run.Clear();
            }
            foreach (var s in samples)
                if (pick(s) >= ExcessPercent) run.Add(s);
                else Close();
            Close();
        }
        return found.OrderBy(e => e.Start).ToList();
    }

    public static readonly (string Name, Func<ResourceSample, double> Pick)[] Resources =
    {
        ("CPU", s => s.Cpu), ("GPU", s => s.Gpu), ("Bellek", s => s.Memory),
    };

    /// <summary>Şu an aşırı olan kaynaklar: son <see cref="ExcessSamples"/> ölçümün hepsi eşiğin üstünde.</summary>
    public static List<string> Hot(IReadOnlyList<ResourceSample> samples) =>
        samples.Count < ExcessSamples ? new List<string>()
            : Resources.Where(r => samples.TakeLast(ExcessSamples).All(s => r.Pick(s) >= ExcessPercent)).Select(r => r.Name).ToList();

    /// <summary>Çalışma sonu özeti: ortalama ve en yüksek değerler tek satırda.</summary>
    public static string Summary(IReadOnlyList<ResourceSample> samples)
    {
        static string P(double v) => "%" + Math.Round(v).ToString(CultureInfo.InvariantCulture);
        var parts = new List<string>();
        void Add(string label, Func<ResourceSample, double> pick)
        {
            var known = samples.Select(pick).Where(v => v >= 0).ToList();
            if (known.Count > 0) parts.Add($"{label} ort. {P(known.Average())}, en çok {P(known.Max())}");
        }
        Add("CPU", s => s.Cpu);
        Add("Backup360 ve araçları", s => s.Own);
        Add("GPU", s => s.Gpu);
        Add("bellek", s => s.Memory);
        var disk = samples.Select(s => s.DiskMbps).Where(v => v >= 0).ToList();
        if (disk.Count > 0) parts.Add($"disk ort. {disk.Average():0.0} MB/sn, en çok {disk.Max():0.0} MB/sn");
        return "Kaynak kullanımı: " + string.Join(" · ", parts);
    }

    public static string SamplesFile(long runId) => Path.Combine(RunLog.RunsDir, $"{runId}.kaynak.json");

    public static void Save(long runId, IReadOnlyList<ResourceSample> samples)
    {
        try { File.WriteAllText(SamplesFile(runId), JsonSerializer.Serialize(samples)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static List<ResourceSample> Load(long runId)
    {
        try { return JsonSerializer.Deserialize<List<ResourceSample>>(File.ReadAllText(SamplesFile(runId))) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    // ---- Windows API ---------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private static (long Idle, long Total) SystemTimes() =>
        GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : (0, 0);   // çekirdek süresi boşta süreyi içerir

    private static double MemoryLoad()
    {
        var m = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref m) ? m.Load : -1;
    }

    /// <summary>Performans sayaçları: GPU motorlarının kullanımı ve toplam disk hızı. Sayaç yoksa -1 döner.</summary>
    private sealed class Pdh : IDisposable
    {
        private const uint FormatDouble = 0x00000200, MoreData = 0x800007D2;
        private readonly IntPtr _query;
        private readonly IntPtr _gpu, _disk;

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr items);
        [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);

        private Pdh(IntPtr query, IntPtr gpu, IntPtr disk) => (_query, _gpu, _disk) = (query, gpu, disk);

        public static Pdh? TryOpen()
        {
            try
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out var q) != 0) return null;
                if (PdhAddEnglishCounterW(q, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out var gpu) != 0) gpu = IntPtr.Zero;
                if (PdhAddEnglishCounterW(q, @"\PhysicalDisk(_Total)\Disk Bytes/sec", IntPtr.Zero, out var disk) != 0) disk = IntPtr.Zero;
                PdhCollectQueryData(q);   // Oran sayaçları iki ölçüm arasını hesaplar; ilk ölçüm başlangıçtır.
                return new Pdh(q, gpu, disk);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
        }

        public (double Gpu, double Disk) Read()
        {
            if (PdhCollectQueryData(_query) != 0) return (-1, -1);
            double gpu = -1, disk = -1;
            if (_gpu != IntPtr.Zero)
            {
                // Görev Yöneticisi gibi: her motorun süreçlerdeki kullanımı toplanır, en yoğun motor GPU kullanımıdır.
                var engines = new Dictionary<string, double>();
                foreach (var (name, value) in Items(_gpu))
                {
                    var at = name.IndexOf("luid_", StringComparison.Ordinal);
                    var key = at >= 0 ? name[at..] : name;
                    engines[key] = engines.GetValueOrDefault(key) + value;
                }
                gpu = engines.Count > 0 ? Math.Clamp(engines.Values.Max(), 0, 100) : 0;
            }
            if (_disk != IntPtr.Zero)
            {
                var items = Items(_disk);
                if (items.Count > 0) disk = items.Sum(i => i.Value) / (1024 * 1024);
            }
            return (gpu, disk);
        }

        private static List<(string Name, double Value)> Items(IntPtr counter)
        {
            var result = new List<(string, double)>();
            uint size = 0;
            if (PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out _, IntPtr.Zero) != MoreData || size == 0) return result;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out var count, buffer) != 0) return result;
                // PDH_FMT_COUNTERVALUE_ITEM_W: ad işaretçisi, durum (4 bayt + hizalama), double değer.
                var stride = IntPtr.Size + 8 + 8;
                for (var i = 0; i < count; i++)
                {
                    var item = buffer + i * stride;
                    var status = Marshal.ReadInt32(item + IntPtr.Size);
                    if (status != 0) continue;
                    var value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + IntPtr.Size + 8));
                    result.Add((Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "", value));
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return result;
        }

        public void Dispose() => PdhCloseQuery(_query);
    }
}
