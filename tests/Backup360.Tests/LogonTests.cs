using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>Oturum kapalıyken çalışan görevler: Windows'un hata metinleri anlaşılır açıklamaya çevrilir.</summary>
public class LogonTests
{
    [Theory]
    [InlineData("Register-ScheduledTask : Kullanıcı adı veya parola hatalı.", "parolası yanlış")]
    [InlineData("Register-ScheduledTask : The user name or password is incorrect.", "parolası yanlış")]
    [InlineData("Son sonuç 0x8007052E", "parolası yanlış")]
    [InlineData("Logon failure: the user has not been granted the requested logon type at this computer.", "Toplu iş olarak oturum açma")]
    [InlineData("0x80070569", "Toplu iş olarak oturum açma")]
    public void Windows_logon_errors_are_explained(string detail, string expected) =>
        Assert.Contains(expected, TaskPlanner.ExplainLogon(detail));

    [Fact]
    public void Other_errors_are_left_as_they_are() => Assert.Null(TaskPlanner.ExplainLogon("Erişim engellendi."));

    [Fact]
    public void Windows_password_never_goes_into_the_settings_backup()
    {
        using var s = new Sandbox();
        Db.SetSetting(TaskPlanner.LogonSetting, Secrets.Protect("windows-parolasi"));
        var dir = Directory.CreateDirectory(Path.Combine(s.Root, "ayar")).FullName;
        var file = ConfigBackup.Export("kurtarma-parolasi", dir, DateTime.Now);
        Db.SetSetting(TaskPlanner.LogonSetting, Secrets.Protect("windows-parolasi"));
        ConfigBackup.Restore(file, "kurtarma-parolasi");
        Assert.True(string.IsNullOrEmpty(Db.GetSetting(TaskPlanner.LogonSetting)));
        Assert.False(TaskPlanner.RunsLoggedOff);
    }
}
