using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>Düşük etki modu: sıkıştırıcı düşük öncelik ve sınırlı çekirdekle, SQL yedeği sunucuda sıkıştırılarak.</summary>
public class LowImpactTests
{
    [Fact]
    public void Low_impact_caps_threads_at_half_the_cores_and_keeps_memory_rungs()
    {
        var sevenZip = Formats.Get("7z");
        var cap = Archiver.LowImpactThreads;
        Assert.Equal(Math.Max(1, Environment.ProcessorCount / 2), cap);

        Assert.Empty(Archiver.CompressionArgs(sevenZip, 0, false));
        Assert.Equal(new[] { "-mmt=" + cap }, Archiver.CompressionArgs(sevenZip, 0, true));
        // Bellek yetmezliğinde inilen basamak daha düşükse o kalır; düşük etki modu iş parçacığını artırmaz.
        Assert.Contains("-mmt=" + Math.Min(4, cap), Archiver.CompressionArgs(sevenZip, 1, true));
        Assert.Equal(new[] { "-mmt=1", "-md=16m" }, Archiver.CompressionArgs(sevenZip, 3, true));
        // Sıkıştırmasız paketlerde (tar, wim) iş parçacığı argümanı eklenmez.
        Assert.Empty(Archiver.CompressionArgs(Formats.Get("tar"), 0, true));

        // Sıkıştırıcı her işte SQL Server'ın gerisinde kalır; düşük etki modu ayrıca doğrulamayı da sınırlar.
        Assert.Equal(System.Diagnostics.ProcessPriorityClass.BelowNormal, Archiver.Priority);
        Assert.Empty(Archiver.VerifyArgs(false));
        Assert.Equal(new[] { "-mmt=" + Archiver.LowImpactVerifyThreads }, Archiver.VerifyArgs(true));
        Assert.InRange(Archiver.LowImpactVerifyThreads, 1, cap);
        Assert.Contains("payı %92", RunLog.HotNote("CPU", 100, 92));
        Assert.DoesNotContain("payı", RunLog.HotNote("Bellek", 95, 93));
    }

    [Fact]
    public void Sql_backup_is_compressed_on_the_server_only_in_low_impact_mode_and_not_on_express()
    {
        Assert.DoesNotContain("COMPRESSION", MsSql.BackupOptions("full", true, false));
        Assert.Equal(new[] { "INIT", "FORMAT", "CHECKSUM", "COPY_ONLY", "COMPRESSION" }, MsSql.BackupOptions("full", true, true));
        Assert.Equal(new[] { "INIT", "FORMAT", "CHECKSUM", "COMPRESSION" }, MsSql.BackupOptions("log", false, true));
        Assert.False(MsSql.SupportsCompression(4));   // Express, LocalDB
        Assert.True(MsSql.SupportsCompression(2));    // Standard
        Assert.True(MsSql.SupportsCompression(3));    // Enterprise, Developer
    }

    [Theory]
    [InlineData("7z")]
    [InlineData("zip")]
    [InlineData("tar.gz")]
    public async Task Low_impact_archive_is_complete_and_verifies(string format)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "b360-low-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "kaynak")).FullName;
            for (var i = 0; i < 5; i++) File.WriteAllText(Path.Combine(source, $"dosya{i}.txt"), string.Concat(Enumerable.Repeat($"satır {i} ", 20000)));
            var f = Formats.Get(format);
            var result = await Archiver.CreateAsync(f, new ArchiveRequest(new[] { source }, Array.Empty<string>(), Path.Combine(root, "arsiv"), 9, f.Password ? "Gizli1!" : null, LowImpact: true), null, default);
            await Archiver.VerifyAsync(f, result.Path, f.Password ? "Gizli1!" : null, default, lowImpact: true);

            var back = Path.Combine(root, "geri");
            await Archiver.ExtractAsync(f, result.Path, back, f.Password ? "Gizli1!" : null, default);
            for (var i = 0; i < 5; i++)
                Assert.Equal(File.ReadAllText(Path.Combine(source, $"dosya{i}.txt")), File.ReadAllText(Path.Combine(back, "kaynak", $"dosya{i}.txt")));
        }
        finally { Directory.Delete(root, true); }
    }
}
