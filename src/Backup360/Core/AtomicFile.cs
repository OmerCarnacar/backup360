namespace Backup360.Core;

/// <summary>
/// Dosyayı ya tam ya hiç yazar: önce yanına geçici adla yazılır, diske işlenir, sonra tek adımda adı verilir.
/// Yarıda kesilirse (elektrik, durdurma, dolu disk) son adla yarım dosya oluşmaz ve eski dosya yerinde kalır.
/// </summary>
public static class AtomicFile
{
    public const string Temporary = ".b360tmp";

    public static void Write(string path, byte[] data) => Publish(path, true, temp =>
    {
        using var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
        file.Write(data);
        file.Flush(true);
    });

    /// <summary>Kopya diske işlenmeden dönmez; kaynak ancak bundan sonra güvenle silinebilir.</summary>
    public static void Copy(string source, string target, bool overwrite = true, Action<string>? verify = null) => Publish(target, overwrite, temp =>
    {
        File.Copy(source, temp, true);
        Flush(temp);
        verify?.Invoke(temp);
    });

    /// <summary>Aynı diskte tek adımlık taşıma; farklı diskte kaynak, kopya tamamlanmadan silinmez.</summary>
    public static void Move(string source, string target)
    {
        if (string.Equals(Path.GetPathRoot(Path.GetFullPath(source)), Path.GetPathRoot(Path.GetFullPath(target)), StringComparison.OrdinalIgnoreCase))
        {
            File.Move(source, target, true);
            return;
        }
        Copy(source, target);
        File.Delete(source);
    }

    /// <summary>Windows'un önbelleğinde bekleyen veriyi diske yazdırır.</summary>
    public static void Flush(string path)
    {
        // Salt okunur dosya yazmaya açılamaz; özniteliği geçici olarak kaldırılır.
        var attributes = File.GetAttributes(path);
        var readOnly = attributes.HasFlag(FileAttributes.ReadOnly);
        var modified = File.GetLastWriteTimeUtc(path);
        if (readOnly) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            file.Flush(true);
        }
        finally
        {
            if (File.GetLastWriteTimeUtc(path) != modified) File.SetLastWriteTimeUtc(path, modified);
            if (readOnly) File.SetAttributes(path, attributes);
        }
    }

    private static void Publish(string path, bool overwrite, Action<string> write)
    {
        var temp = path + Temporary;
        try
        {
            write(temp);
            File.Move(temp, path, overwrite);
        }
        catch
        {
            try { Paths.DeleteFile(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
