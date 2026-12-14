using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

public class RunStepsTests
{
    [Fact]
    public void Step_view_is_rebuilt_only_when_its_content_changes()
    {
        var t = new DateTime(2026, 12, 14, 16, 48, 41);
        var steps = new List<RunStep> { new(t, "tam yedek alınıyor", false), new(t, "Proje.zip: sıkıştırılıyor...", false) };
        var a = new RunItem("Proje", t, t, RunItem.Running, steps);
        // Aynı içerik, farklı bitiş zamanı (süre ilerliyor): görünüm yeniden kurulmaz.
        Assert.Equal(Backup360.UI.JobDetailWindow.ViewKey(a, true), Backup360.UI.JobDetailWindow.ViewKey(a with { End = t.AddMinutes(3) }, true));
        // Yeni adım ya da durum değişikliği görünümü yeniler.
        var more = a with { Steps = steps.Append(new RunStep(t.AddMinutes(2), "doğrulanıyor", false)).ToList() };
        Assert.NotEqual(Backup360.UI.JobDetailWindow.ViewKey(a, true), Backup360.UI.JobDetailWindow.ViewKey(more, true));
        Assert.NotEqual(Backup360.UI.JobDetailWindow.ViewKey(a, true), Backup360.UI.JobDetailWindow.ViewKey(a with { Status = RunItem.Done }, true));
    }

    private static readonly string[] Log =
    {
        "2026-12-09 02:00:03  === Yedekleme: GunlukYedek ===",
        "2026-12-09 02:00:04    Always On sağlıklı: tüm replikalar bağlı ve eşitleniyor.",
        "2026-12-09 02:00:05  [ERP] SQL Server yedeği alınıyor (full)...",
        "2026-12-09 02:10:05  [ERP] RESTORE VERIFYONLY...",
        "2026-12-09 02:15:05  [ERP_FULL.7z] sıkıştırılıyor...",
        "2026-12-09 02:45:05  [ERP_FULL.7z] doğrulanıyor (1200,0 MB)...",
        "2026-12-09 02:50:05  [ERP_FULL.7z] gönderiliyor: Y:/Yedek:SQL",
        "2026-12-09 02:55:05  [ERP_FULL.7z] tamam.",
        "2026-12-09 02:55:06  [Muhasebe_FULL] HATA: The transaction log for database 'Muhasebe' is full due to 'LOG_BACKUP'.",
        "One or more recovery units belonging to database 'Muhasebe' failed to generate a checkpoint.",
        "2026-12-09 02:55:07    değişmedi, atlandı: Arsiv",
        "2026-12-09 02:55:08  [Stok] SQL Server yedeği alınıyor (full)...",
    };

    [Fact]
    public void Run_log_is_read_item_by_item_and_step_by_step()
    {
        var items = RunSteps.Parse(Log, running: true).ToDictionary(i => i.Name);
        Assert.Equal(new[] { RunSteps.General, "ERP", "Muhasebe", "Arsiv", "Stok" }, items.Keys);

        var erp = items["ERP"];
        Assert.Equal(RunItem.Done, erp.Status);
        Assert.Equal(6, erp.Steps.Count);
        Assert.Equal(TimeSpan.FromMinutes(55), erp.Duration);
        Assert.Equal("ERP_FULL.7z: sıkıştırılıyor...", erp.Steps[2].Text);

        var failed = items["Muhasebe"];
        Assert.Equal(RunItem.Failed, failed.Status);
        Assert.Contains("failed to generate a checkpoint", failed.Steps[0].Text);   // çok satırlı ileti birleşir

        Assert.Equal(RunItem.Skipped, items["Arsiv"].Status);
        Assert.Equal(RunItem.Running, items["Stok"].Status);
        Assert.Equal(RunItem.Stopped, RunSteps.Parse(Log, running: false).Single(i => i.Name == "Stok").Status);
    }

    [Theory]
    [InlineData("ERP_FULL.7z", "ERP")]
    [InlineData("ERP_LOG.trn.7z", "ERP")]
    [InlineData("AI PROJE.zip", "AI PROJE")]
    [InlineData("Satis_20261109-020000.7z", "Satis_20261109-020000")]
    [InlineData("FULL", "FULL")]
    public void Different_names_of_the_same_item_are_merged(string label, string key) => Assert.Equal(key, RunSteps.ItemKey(label));
}
