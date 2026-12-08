using System.Net.Http.Headers;
using System.Text.Json;

namespace Backup360.Core;

/// <summary>
/// GitHub'daki en son sürümü okur. Yalnızca herkese açık sürüm bilgisi istenir; kullanıcıya ya da bilgisayara
/// ait hiçbir bilgi gönderilmez. İnternet yoksa sessizce null döner, program etkilenmez.
/// </summary>
public static class UpdateCheck
{
    private const string Url = "https://api.github.com/repos/OmerCarnacar/backup360/releases/latest";
    private static Task<string?>? _latest;

    /// <summary>En son yayımlanan sürüm (ör. 2026.12.08.0842); süreç boyunca bir kez sorulur.</summary>
    public static Task<string?> LatestAsync() => _latest ??= FetchAsync();

    private static async Task<string?> FetchAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Backup360", "1"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await Web.Client.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            return doc.RootElement.TryGetProperty("tag_name", out var tag) ? tag.GetString()?.TrimStart('v', 'V') : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Sürümler sayı sayı karşılaştırılır: 2026.12.08.0842 &gt; 2026.12.07.1543.</summary>
    public static bool IsNewer(string? latest, string current)
    {
        if (latest == null) return false;
        static long[] Parts(string v) => v.Split('.', '+', '-').Select(p => long.TryParse(p, out var n) ? n : 0).ToArray();
        var (a, b) = (Parts(latest), Parts(current));
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var (x, y) = (i < a.Length ? a[i] : 0, i < b.Length ? b[i] : 0);
            if (x != y) return x > y;
        }
        return false;
    }
}
