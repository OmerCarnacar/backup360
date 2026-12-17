using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Backup360.Core;

/// <summary>
/// Backup360'ın kullanabileceği çekirdek sınırı. Sınır iş parçacığı sayısıyla değil, çekirdek maskesiyle sağlanır:
/// bütün yedek süreçleri ve onların başlattığı araçlar aynı çekirdeklere bağlanır. Böylece aynı anda kaç iş
/// çalışırsa çalışsın toplam kullanım sınırı aşamaz; işlerin birbirinden haberi olması gerekmez.
/// </summary>
public static class CpuLimit
{
    public const string Setting = "cpu_cores";

    /// <summary>SQL Server'ın çalıştığı makinede, ayar hiç değiştirilmediyse kullanılan sınır.</summary>
    public const int SqlServerDefault = 2;

    private static readonly Lazy<bool> Detected = new(DetectSqlServer);

    /// <summary>Testler makinede SQL Server kurulu olup olmamasından etkilenmesin diye atanabilir.</summary>
    public static bool? SqlServerOverride { get; set; }

    /// <summary>Bu makinede (devre dışı olmayan) bir SQL Server hizmeti kurulu mu?</summary>
    public static bool SqlServerHere => SqlServerOverride ?? Detected.Value;

    private static bool DetectSqlServer()
    {
        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            foreach (var name in services?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                if (!IsSqlServerService(name)) continue;
                using var service = services!.OpenSubKey(name);
                if (service?.GetValue("Start") is not 4) return true;   // 4 = devre dışı
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return false;
    }

    public static bool IsSqlServerService(string name) =>
        name.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) || name.StartsWith("MSSQL$", StringComparison.OrdinalIgnoreCase);

    /// <summary>Makinenin çekirdek sayısı. Environment.ProcessorCount, süreç sınırlıyken yalnızca izin verilenleri sayar.</summary>
    public static int MachineCores => SystemMask() is var mask and not 0 ? BitOperations.PopCount(mask) : Environment.ProcessorCount;

    public static int Default => SqlServerHere ? SqlServerDefault : 0;

    /// <summary>En fazla kullanılacak çekirdek; 0 = sınır yok.</summary>
    public static int Cores
    {
        get
        {
            string? text = null;
            // Ayar okunamazsa (veritabanı kilitli) yedek durmaz, varsayılan sınır geçerli olur.
            try { text = Db.GetSetting(Setting); } catch (Microsoft.Data.Sqlite.SqliteException) { }
            var chosen = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : Default;
            return chosen >= MachineCores ? 0 : chosen;
        }
    }

    public static void Save(int cores) => Db.SetSetting(Setting, Math.Max(0, cores).ToString(CultureInfo.InvariantCulture));

    /// <summary>SQL Server makinesinde yalnızca boşta kalan işlemci kullanılır; başka makinede normalin altı yeterlidir.</summary>
    public static ProcessPriorityClass Priority => SqlServerHere ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal;

    /// <summary>İzin verilen çekirdekler: sondan başlayarak sınır kadar. 0 = sınır yok.</summary>
    public static ulong Mask(ulong system, int cores)
    {
        if (cores <= 0 || cores >= BitOperations.PopCount(system)) return 0;
        ulong mask = 0;
        for (var bit = 63; bit >= 0 && cores > 0; bit--)
        {
            if ((system & (1UL << bit)) == 0) continue;
            mask |= 1UL << bit;
            cores--;
        }
        return mask;
    }

    /// <summary>Süreci izin verilen çekirdeklere bağlar; başlattığı araçlar da bu sınırı devralır.</summary>
    public static void Pin(Process p)
    {
        if (Mask(SystemMask(), Cores) is var mask and not 0) Try(() => p.ProcessorAffinity = unchecked((nint)mask));
    }

    /// <summary>
    /// Penceresiz yedek süreçleri için: sınır sürecin içindeki işlere de (zstd, parmak izi, kopyalama) uygulanır.
    /// Arayüz süreci hiçbir zaman sınırlanmaz, bu yüzden pencere donmaz.
    /// </summary>
    public static void ApplyToThisProcess()
    {
        using var self = Process.GetCurrentProcess();
        Pin(self);
        if (SqlServerHere) Try(() => self.PriorityClass = Priority);
    }

    /// <summary>
    /// Arayüz sürecindeki ağır iş (geri yüklemede parmak izi, zstd) yalnızca kendi iş parçacığında sınırlanır.
    /// Eşzamansız bekleme içermeyen bir blokta kullanılmalıdır; blok bitince iş parçacığı eski hâline döner.
    /// </summary>
    public static IDisposable HeavyThread() => new ThreadScope();

    private sealed class ThreadScope : IDisposable
    {
        private readonly nuint _before;
        private readonly ThreadPriority _priority = Thread.CurrentThread.Priority;

        public ThreadScope()
        {
            if (Mask(SystemMask(), Cores) is var mask and not 0) _before = SetThreadAffinityMask(GetCurrentThread(), (nuint)mask);
            if (SqlServerHere) Thread.CurrentThread.Priority = ThreadPriority.Lowest;
        }

        public void Dispose()
        {
            if (_before != 0) SetThreadAffinityMask(GetCurrentThread(), _before);
            Thread.CurrentThread.Priority = _priority;
        }
    }

    // Sınır konulamazsa (süreç hemen bittiyse ya da yetki yoksa) yedek yine alınır.
    private static void Try(Action set)
    {
        try { set(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    internal static ulong SystemMask() => GetProcessAffinityMask(GetCurrentProcess(), out _, out var system) ? system : 0;

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(nint process, out nuint own, out nuint system);

    [DllImport("kernel32.dll")]
    private static extern nuint SetThreadAffinityMask(nint thread, nuint mask);
}
