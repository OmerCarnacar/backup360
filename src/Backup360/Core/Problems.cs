using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Backup360.Core;

public sealed record Problem(long Id, string Time, string Kind, long RefId, string Name, string Item, string Level, string Message, string? Resolved)
{
    public bool IsOpen => Resolved == null;
}

/// <summary>
/// Hata ve uyarı defteri. Günlüğe yazılan her satır buradan geçer: hata, uyarı, yedeklenemeyen dosya ve
/// aktarılamayan öğe ayrı kayıt olur. Aynı öğe sonradan başarıyla tamamlanınca kaydı kendiliğinden kapanır.
/// </summary>
public static class Problems
{
    public const string Error = "error", Warning = "warning";

    private static readonly Regex ItemError = new(@"^\[(?<item>[^\]]+)\]\s+HATA:\s*(?<msg>.*)$", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ItemDone = new(@"^\[(?<item>[^\]]+)\]\s+tamam\.$", RegexOptions.Compiled);

    /// <summary>Günlük satırını sınıflandırır; sorun değilse null döner.</summary>
    public static (string Level, string Item, string Message)? Classify(string message)
    {
        var text = message.Trim();
        if (text.Length == 0) return null;
        if (ItemError.Match(text) is { Success: true } m) return (Error, m.Groups["item"].Value, m.Groups["msg"].Value);

        if (text.StartsWith("HATA", StringComparison.Ordinal))
        {
            var cut = text.IndexOf(':');
            var rest = cut >= 0 ? text[(cut + 1)..].Trim() : text;
            // Dosya dosya aktarımda satır girintilidir: "  HATA: yol: neden".
            if (message.StartsWith("  ", StringComparison.Ordinal) && rest.IndexOf(": ", StringComparison.Ordinal) is > 0 and var split)
                return (Error, rest[..split], rest[(split + 2)..]);
            return (Error, "", rest);
        }
        if (text.StartsWith("SORUN ", StringComparison.Ordinal))
        {
            var rest = text[6..];
            var split = rest.LastIndexOf(": ", StringComparison.Ordinal);
            return split > 0 ? (Error, rest[..split], rest[(split + 2)..]) : (Error, "", rest);
        }
        if (text.StartsWith("DURDURULDU", StringComparison.Ordinal)) return (Error, "", text);
        if (text.StartsWith("Ulaşılamadı:", StringComparison.Ordinal)) return (Warning, "", text);
        if (text.StartsWith("uyarı:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = text[6..].Trim();
            if (rest.Contains("Scan WARNINGS", StringComparison.OrdinalIgnoreCase)) return null;
            const string unread = "yedeklenemedi: ";
            if (rest.StartsWith(unread, StringComparison.Ordinal))
            {
                var body = rest[unread.Length..];
                var split = body.LastIndexOf(" : ", StringComparison.Ordinal);
                return split > 0 ? (Warning, body[..split], "Yedeklenemedi: " + body[(split + 3)..]) : (Warning, body, "Yedeklenemedi");
            }
            return (Warning, "", rest);
        }
        return null;
    }

    public const string GoTargets = "targets", GoJob = "job", GoRetry = "retry", GoHealth = "health", GoSettings = "settings";

    /// <summary>Hata iletisinden kullanıcının yapacağı işi ve çözümün bulunduğu yeri çıkarır.</summary>
    public static (string Text, string Go) Advice(string message)
    {
        bool Has(params string[] parts) => parts.Any(p => message.Contains(p, StringComparison.OrdinalIgnoreCase));
        if (LogFull(message) is { } full)
            return (full.Wait switch
            {
                "LOG_BACKUP" => $"SQL Server'da {full.Db} veritabanının işlem günlüğü (log dosyası) doldu, çünkü günlük yedeği (log yedeği) alınmıyor. Veritabanı tam kurtarma modunda (FULL); bu modda günlük yalnızca log yedeği alınınca boşalır. Günlük dolu kaldıkça veritabanına yazılamaz, bu veritabanını kullanan programlar hata verebilir. Acil: SQL Server'da bu veritabanının log yedeğini alın (ya da bilgi işlem/DBA'ya bildirin), sonra düzenli log yedeği planlayın. Backup360'ta SQL Yedekleme → Yeni iş → Yedek türü \"Günlük (Log)\" ile saatte bir alınabilir. SQL Server Management Studio'da çalıştırılacak komut: BACKUP LOG [{full.Db}] TO DISK = N'{full.Db}_LOG.trn' WITH COMPRESSION, CHECKSUM;",
                "ACTIVE_TRANSACTION" => $"SQL Server'da {full.Db} veritabanının işlem günlüğü doldu, çünkü çok uzun süren açık bir işlem var. Bilgi işlem/DBA ile açık işlemi bulup (DBCC OPENTRAN) bitirin; ardından işi yeniden çalıştırın.",
                "AVAILABILITY_REPLICA" => $"SQL Server'da {full.Db} veritabanının işlem günlüğü doldu, çünkü Always On ikincil replikası geride kalmış ya da bağlı değil. Yedek Sağlığı sayfasındaki Always On durumunu kontrol edin; replika eşitlenince günlük boşalır.",
                _ => $"SQL Server'da {full.Db} veritabanının işlem günlüğü doldu ({full.Wait}). Günlük dosyasının bulunduğu diskte yer olduğunu ve günlüğün büyüme sınırını bilgi işlem/DBA ile kontrol edin.",
            }, GoJob);
        if (Has("Zamanlanmış görevler başlatılamıyor"))
            return ("Windows parolası değişmiş ya da hesabın toplu iş hakkı kaldırılmış; hiçbir zamanlanmış yedek çalışmıyor. Ayarlar → Zamanlanmış yedekler bölümünden Windows parolasını yeniden girin.", GoSettings);
        if (Has("SQL Server yanıt vermedi", "Execution Timeout Expired"))
            return ("SQL Server iş başladığında meşguldü ya da ulaşılamıyordu; yedek alınmadı. İşi yeniden çalıştırın. Canlı Günlük'te o anda sunucuda çalışan işlemler yazar; aynı saatte bakım, dizin yenileme ya da başka bir yedek varsa işin saatini değiştirin.", GoRetry);
        if (Has("diskinde yer yetersiz", "diski dolmak üzere", "diski dolacak"))
            return ("Diskte yer açın: gereksiz dosyaları ya da eski yedekleri silin, işlerin saklanacak yedek sayısını azaltın veya Ayarlar'dan geçici klasörü daha boş bir diske alın. Alan açılınca kayıt kendiliğinden kapanır.", GoSettings);
        if (Has("Ayar yedeği alınamadı"))
            return ("Programın ayar yedeği alınamadı. Ayarlar sayfasındaki Ayar yedeği bölümünde klasörü ya da hedefi ve kurtarma parolasını kontrol edip \"Şimdi al\" ile deneyin.", GoSettings);
        if (Has("Hedef bağlı değil", "hedef tanımlı değil"))
            return ("İşin kullandığı hedef tanımlı değil. Hedefler sayfasında aynı adla tanımlayın ya da işin Hedef sekmesinden başka bir hedef seçin.", GoTargets);
        if (Has("yeniden tanımlayın", "oturumu geçersiz", "kabul edilmedi", "invalid_grant"))
            return ("Hedefin giriş bilgisi geçersiz. Hedefler sayfasında hedefi kaldırıp aynı adla yeniden tanımlayın.", GoTargets);
        if (Has("Drive API etkin değil"))
            return ("Google projenizde Drive API kapalı. Hedefler sayfasındaki tanımlama ekranından \"Drive API'yi etkinleştir\" düğmesiyle açın.", GoTargets);
        if (Has("depolama alanı dolu"))
            return ("Hedefte yer kalmadı. Hedefte yer açın ya da işin saklanacak yedek sayısını azaltın, sonra işi yeniden çalıştırın.", GoJob);
        if (Has("not enough space on the disk", "Diskte yeterli alan yok", "Diskte yeterli yer yok"))
            return ("Hedef diskte yer kalmadı. Hedefteki eski yedeklerden silin ya da işin Düzenle ekranında saklanacak yedek sayısını azaltın, sonra işi yeniden çalıştırın. Bir daha olmaması için aynı ekranda \"Hedef diskte yer kalmazsa en eski yedekleri sırayla sil\" seçeneğini açabilirsiniz; her öğenin en yeni yedeği korunur.", GoJob);
        if (Has("istek sınırı"))
            return ("Sağlayıcı geçici olarak yavaşlattı. Birkaç dakika bekleyip işi yeniden çalıştırın.", GoRetry);
        if (Has("fidye"))
            return ("Kaynak klasörlerde şifrelenme belirtisi görüldü. Dosyaları kontrol edin; yanlış alarmsa Ayarlar'daki korumayı gözden geçirin.", GoSettings);
        if (Has(BackupAudit.NotFound))
            return ("Yedek dosyası hedefte yok. Yedeği bilerek sildiyseniz ya da proje artık yoksa sorunu çözüldü işaretleyin; denetim bir daha bildirmez. Değilse işi yeniden çalıştırıp yeni bir yedek alın.", GoHealth);
        if (Has("Mesai saatinde kendiliğinden başlatılmadı"))
            return ("Yapmanız gereken bir şey yok: iş mesai bitince kendiliğinden başlar ve kayıt kapanır. Beklemek istemiyorsanız işi elle başlatın. Saatleri Ayarlar'daki Sunucu yükü bölümünden değiştirebilirsiniz.", GoSettings);
        if (Has("başarılı yedek bekleniyor"))
            return ("İş zamanında başarılı yedek alamadı. Bilgisayarın o saatte açık olduğunu, işin zamanlamasını ve Geçmiş'teki son çalışmaların hatasını kontrol edin; işi hemen elle başlatabilirsiniz. İş başarıyla bitince uyarı kendiliğinden kapanır.", GoRetry);
        if (Has("bozuk", "parmak izi"))
            return ("Yedek dosyası hedefte eksik ya da bozuk. İşi yeniden çalıştırıp yeni bir yedek alın, ardından Yedek Sağlığı denetimini çalıştırın.", GoHealth);
        if (Has("allocate", "bellek"))
            return ("Sıkıştırmaya bellek yetmedi. İşin sıkıştırma seviyesini düşürün ya da büyük klasörleri hariç tutun.", GoJob);
        if (Has("kullanıldığından", "kullanılıyor", "erişemiyor", "Erişim engellendi", "Yedeklenemedi"))
            return ("Dosya açık, kilitli ya da izniniz yok. Dosyayı kullanan programı kapatıp işi yeniden çalıştırın; dosya hep açıksa işin \"Hariç tutulacaklar\" alanına ekleyin.", GoJob);
        if (Has("kaynak bulunamadı", "klasör bulunamadı", "Kaynakların hiçbiri", "Kaynak klasörlerin hiçbiri"))
            return ("Kaynak klasör yerinde değil (taşınmış, silinmiş ya da disk takılı değil). İşin Kaynaklar sekmesini düzeltin.", GoJob);
        if (Has("zaman aşımı", "bağlantı", "kaldığı yerden", "yanıt vermedi"))
            return ("Bağlantı kesildi. İnternet bağlantısını kontrol edip işi yeniden çalıştırın; gönderim kaldığı yerden sürer.", GoRetry);
        return ("İşi yeniden çalıştırın. Sorun sürerse Canlı Günlük'te bu işin ayrıntılı kaydına bakın.", GoRetry);
    }

    private static readonly System.Text.RegularExpressions.Regex LogFullPattern = new(
        @"transaction log for database '(?<db>[^']+)' is full(?: due to '(?<wait>[^']+)')?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static (string Db, string Wait)? LogFull(string message) =>
        LogFullPattern.Match(message) is { Success: true } m ? (m.Groups["db"].Value, m.Groups["wait"].Success ? m.Groups["wait"].Value : "") : null;

    /// <summary>Listede gösterilecek kısa, Türkçe özet; tam ileti ayrıntıda görünür.</summary>
    public static string Summary(string message)
    {
        if (LogFull(message) is { } full)
            return full.Wait == "LOG_BACKUP"
                ? $"{full.Db} işlem günlüğü dolu: log yedeği alınmıyor, veritabanına yazılamayabilir"
                : $"{full.Db} işlem günlüğü dolu ({full.Wait})";
        return message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? message;
    }

    private static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Günlük satırını işler. Yedeği asla durdurmaz: defter yazılamazsa sessizce geçilir.</summary>
    public static void Capture(string kind, long refId, string name, string message, DateTime? runStarted = null)
    {
        try
        {
            var text = message.Trim();
            // Çalışma tüm öğeleri dolaşıp bitti: bu turda yeniden görülmeyen eski kayıtlar artık geçerli değildir.
            // Gecikme alarmı ise ancak yedek gerçekten alınınca (başarılı ya da uyarılı) kapanır.
            if (runStarted is { } since && text.StartsWith("Bitti:", StringComparison.Ordinal))
                Db.Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL AND kind=$k AND ref_id=$r AND time<$s AND (item<>$o OR $g=1)",
                    ("$t", Now()), ("$k", kind), ("$r", refId), ("$s", since.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                    ("$o", Freshness.Item), ("$g", text is "Bitti: success" or "Bitti: warning" ? 1 : 0));
            if (ItemDone.Match(text) is { Success: true } done)
            {
                Db.Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL AND kind=$k AND ref_id=$r AND item=$i", ("$t", Now()), ("$k", kind), ("$r", refId), ("$i", done.Groups["item"].Value));
                return;
            }
            if (text == "Bitti: success")
            {
                Db.Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL AND kind=$k AND ref_id=$r", ("$t", Now()), ("$k", kind), ("$r", refId));
                return;
            }
            if (Classify(message) is not { } found) return;
            Db.Exec("INSERT INTO problems(time,kind,ref_id,name,item,level,message) VALUES($t,$k,$r,$n,$i,$l,$m)",
                ("$t", Now()), ("$k", kind), ("$r", refId), ("$n", name), ("$i", found.Item), ("$l", found.Level), ("$m", found.Message.Length > 1000 ? found.Message[..1000] : found.Message));
        }
        catch (Exception e) when (e is SqliteException or IOException or InvalidOperationException) { }
    }

    /// <summary>Aynı öğe için açık kayıt yoksa yeni kayıt açar; açıldıysa true.</summary>
    public static bool Open(string kind, long refId, string name, string item, string level, string message)
    {
        // Bakma ve ekleme tek komuttadır: aynı anda çalışan iki görev aynı sorunu iki kez açıp iki kez bildirmez.
        return Db.Exec("""
            INSERT INTO problems(time,kind,ref_id,name,item,level,message) SELECT $t,$k,$r,$n,$i,$l,$m
            WHERE NOT EXISTS(SELECT 1 FROM problems WHERE resolved IS NULL AND kind=$k AND ref_id=$r AND item=$i)
            """, ("$t", Now()), ("$k", kind), ("$r", refId), ("$n", name), ("$i", item), ("$l", level), ("$m", message)) > 0;
    }

    /// <summary>Öğenin açık kaydındaki açıklamayı günceller; yeni kayıt açmaz, yeniden bildirim göndermez.</summary>
    public static int Refresh(string kind, string item, string message) =>
        Db.Exec("UPDATE problems SET message=$m WHERE resolved IS NULL AND kind=$k AND item=$i AND message<>$m", ("$m", message), ("$k", kind), ("$i", item));

    /// <summary>Öğenin açık kayıtlarını kapatır; keepLevel verilirse o seviyedeki kayıt açık kalır.</summary>
    public static int ResolveItem(string kind, string item, string? keepLevel = null) =>
        Db.Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL AND kind=$k AND item=$i AND ($l IS NULL OR level<>$l)",
            ("$t", Now()), ("$k", kind), ("$i", item), ("$l", (object?)keepLevel ?? DBNull.Value));

    /// <summary>Tek bir işin verilen öğedeki açık kayıtlarını kapatır.</summary>
    public static int ResolveItem(string kind, long refId, string item) =>
        Db.Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL AND kind=$k AND ref_id=$r AND item=$i",
            ("$t", Now()), ("$k", kind), ("$r", refId), ("$i", item));

    private static Problem Map(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8));

    /// <summary>days 0 ise tüm kayıtlar; yoksa son N takvim günü (1 = yalnızca bugün).</summary>
    public static List<Problem> List(int days, bool onlyOpen)
    {
        var since = days > 0 ? DateTime.Today.AddDays(1 - days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "0000";
        return Db.Query($"SELECT id,time,kind,ref_id,COALESCE(CASE kind WHEN 'job' THEN (SELECT j.name FROM jobs j WHERE j.id=ref_id) WHEN 'rule' THEN (SELECT u.name FROM rules u WHERE u.id=ref_id) END,name),item,level,message,resolved FROM problems WHERE time>=$s {(onlyOpen ? "AND resolved IS NULL" : "")} ORDER BY id DESC LIMIT 5000", Map, ("$s", since));
    }

    public static (int Errors, int Warnings) OpenCounts()
    {
        var rows = Db.Query("SELECT level, COUNT(*) FROM problems WHERE resolved IS NULL GROUP BY level", r => (r.GetString(0), r.GetInt32(1)));
        return (rows.Where(r => r.Item1 == Error).Sum(r => r.Item2), rows.Where(r => r.Item1 == Warning).Sum(r => r.Item2));
    }

    public static void Resolve(IEnumerable<long> ids)
    {
        var set = ids.ToHashSet();
        Db.Atomic(() =>
        {
            ForgetAcknowledgedLosses(List(0, true).Where(p => set.Contains(p.Id)));
            foreach (var id in set) Db.Exec("UPDATE problems SET resolved=$t WHERE id=$i AND resolved IS NULL", ("$t", Now()), ("$i", id));
        });
    }

    public static int ResolveAll()
    {
        var closed = 0;
        Db.Atomic(() =>
        {
            ForgetAcknowledgedLosses(List(0, true));
            closed = Db.Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL", ("$t", Now()));
        });
        return closed;
    }

    /// <summary>
    /// Hedefte bulunamayan yedeği çözüldü işaretleyen kullanıcı kaybı kabul etmiştir (çoğu zaman yedeği
    /// kendisi silmiştir ya da proje artık yoktur). Kaydı unutulur ki sonraki denetim aynı sorunu yeniden
    /// açmasın. Dosya sonradan hedefe geri konursa denetim onu yeniden kayda alır.
    /// </summary>
    private static void ForgetAcknowledgedLosses(IEnumerable<Problem> problems)
    {
        var items = problems.Where(p => p.Kind == "audit" && p.Message == BackupAudit.NotFound).Select(p => p.Item).ToHashSet(StringComparer.Ordinal);
        if (items.Count == 0) return;
        foreach (var f in Db.BackupFiles().Where(f => f.Status == BackupAudit.Missing && items.Contains($"{f.Target}:{f.Base}/{f.Path}")))
            Db.ForgetBackup(f.Target, f.Base, f.Path);
    }

    /// <summary>Kayıpları listeden kaldırınca onlar için açılmış denetim sorunları da kapanır.</summary>
    public static int ResolveMissingBackups() =>
        Db.Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL AND kind='audit' AND message=$m", ("$t", Now()), ("$m", BackupAudit.NotFound));

    /// <summary>Kapanmış ve 90 günden eski kayıtları siler; açık sorun hiçbir zaman silinmez.</summary>
    public static int Prune() =>
        Db.Exec("DELETE FROM problems WHERE resolved IS NOT NULL AND time<$t", ("$t", DateTime.Today.AddDays(-90).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
}
