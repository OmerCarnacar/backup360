using System.Globalization;
using System.Text.RegularExpressions;

namespace Backup360.Core;

/// <summary>Bir öğenin (veritabanı, klasör, arşiv) bir adımı: ne zaman başladı, ne yapıldı.</summary>
public sealed record RunStep(DateTime Time, string Text, bool Error);

/// <summary>Çalışmadaki bir öğe ve adımları. End: son adımın zamanı; durum günlükten çıkarılır.</summary>
public sealed record RunItem(string Name, DateTime Start, DateTime End, string Status, List<RunStep> Steps)
{
    public const string Done = "Tamam", Failed = "Hata", Skipped = "Atlandı", Running = "Sürüyor", Stopped = "Yarım kaldı";
    public TimeSpan Duration => End - Start;
}

/// <summary>
/// Çalışma günlüğünü öğe öğe, adım adım okur. Satırlar "yyyy-MM-dd HH:mm:ss  ileti" biçimindedir; öğe satırları
/// "[ad] ..." ile başlar. Aynı öğenin farklı adları birleştirilir: SQL yedeği "[ERP]", arşivi "[ERP_FULL.7z]",
/// klasör "[AI PROJE]", arşivi "[AI PROJE.zip]" olarak yazılır.
/// </summary>
public static class RunSteps
{
    public const string General = "İş";

    private static readonly Regex Line = new(@"^(?<t>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s{2}(?<m>.*)$", RegexOptions.Compiled);
    private static readonly Regex ItemLine = new(@"^\[(?<item>[^\]]+)\]\s*(?<rest>.*)$", RegexOptions.Compiled);
    private static readonly Regex Unchanged = new(@"^\s*değişmedi, atlandı:\s*(?<item>.+)$", RegexOptions.Compiled);
    private static readonly Regex Suffix = new(@"(?:\.(?:7z|zip|rar|tar|gz|bak|trn|sql|dump|fbk|db))+$|_(?:FULL|DIFF|LOG)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>"ERP_FULL.7z" → "ERP", "AI PROJE.zip" → "AI PROJE".</summary>
    public static string ItemKey(string label)
    {
        var key = label.Trim();
        for (string before; (before = key) != (key = Suffix.Replace(key, ""));) { }
        return key.Length == 0 ? label : key;
    }

    public static List<RunItem> Parse(IEnumerable<string> lines, bool running)
    {
        var order = new List<string>();
        var steps = new Dictionary<string, List<RunStep>>(StringComparer.OrdinalIgnoreCase);
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, RunStep step)
        {
            if (!steps.TryGetValue(key, out var list)) { steps[key] = list = new(); order.Add(key); }
            list.Add(step);
        }

        DateTime? last = null;
        foreach (var raw in lines)
        {
            var m = Line.Match(raw);
            if (!m.Success)
            {
                // Birden çok satırlı ileti (ör. SQL Server hatasının devamı) önceki adıma eklenir.
                if (last != null && raw.Trim().Length > 0 && order.Count > 0)
                {
                    var list = steps[order[^1]];
                    list[^1] = list[^1] with { Text = list[^1].Text + Environment.NewLine + raw.Trim() };
                }
                continue;
            }
            var time = DateTime.ParseExact(m.Groups["t"].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            last = time;
            var text = m.Groups["m"].Value;
            if (ItemLine.Match(text) is { Success: true } item)
            {
                var rest = item.Groups["rest"].Value;
                Add(ItemKey(item.Groups["item"].Value), new RunStep(time, Describe(item.Groups["item"].Value, rest), rest.StartsWith("HATA", StringComparison.Ordinal)));
            }
            else if (Unchanged.Match(text) is { Success: true } same)
            {
                var key = ItemKey(same.Groups["item"].Value);
                skipped.Add(key);
                Add(key, new RunStep(time, "Değişmemiş, atlandı", false));
            }
            else if (text.Trim().Length > 0)
            {
                var trimmed = text.Trim();
                Add(General, new RunStep(time, trimmed, trimmed.StartsWith("HATA", StringComparison.Ordinal)));
            }
        }

        return order.Select(key =>
        {
            var list = steps[key];
            var status = list.Any(s => s.Error) ? RunItem.Failed
                : skipped.Contains(key) && list.Count == 1 ? RunItem.Skipped
                : key == General || list.Any(s => s.Text.EndsWith("tamam.", StringComparison.OrdinalIgnoreCase) || s.Text.Contains("gerekmedi", StringComparison.OrdinalIgnoreCase)) ? RunItem.Done
                : running ? RunItem.Running : RunItem.Stopped;
            return new RunItem(key, list[0].Time, list[^1].Time, status, list);
        }).ToList();
    }

    /// <summary>Adım metni: arşiv adımlarında hangi dosyanın işlendiği de görünsün.</summary>
    private static string Describe(string label, string rest) =>
        label.Contains('.') ? $"{label}: {rest}" : rest;

    public static List<RunItem> ReadRun(long runId, bool running)
    {
        var file = RunLog.RunFile(runId);
        if (!File.Exists(file)) return new();
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return Parse(lines, running);
    }

    public static string ReadText(long runId)
    {
        var file = RunLog.RunFile(runId);
        if (!File.Exists(file)) return "";
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
