# Kurulum sihirbazı için: çalışan Backup360 işleri ve zamanlanmış görevlerin kullandığı exe.
# Yol, Türkçe karakterler bozulmasın diye UTF-16 kodlarının onaltılık yazımıyla döner.
param([Parameter(Mandatory)][string]$Out)

$busy = 0
$hex = ''
try {
    $p = Get-CimInstance Win32_Process -Filter "Name='Backup360.exe'" -ErrorAction Stop
    $busy = @($p | Where-Object { $_.CommandLine -match '--run-' }).Count
} catch { }
try {
    $exe = Get-ScheduledTask -TaskName 'Backup360-*' -ErrorAction Stop |
        ForEach-Object { $_.Actions | Select-Object -First 1 -ExpandProperty Execute } |
        Where-Object { $_ } | Select-Object -First 1
    if ($exe) { $hex = -join ([char[]]$exe.Trim('"') | ForEach-Object { '{0:X4}' -f [int]$_ }) }
} catch { }
Set-Content -LiteralPath $Out -Value @("busy=$busy", "task=$hex") -Encoding Ascii
