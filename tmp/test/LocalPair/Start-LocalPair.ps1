[CmdletBinding()]
param(
    [switch]$Manual,
    [ValidateRange(0,500)][int]$RttMs=0,
    [ValidateRange(0,50)][int]$LossPermille=0,
    [switch]$CheckOnly,
    [switch]$Hidden
)
$ErrorActionPreference = 'Stop'
if ($RttMs % 2) { throw 'Use an even simulated round-trip time in milliseconds.' }
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\smooth'))
$base = Join-Path $root 'profiles'
$local = Join-Path $env:USERPROFILE 'AppData\LocalLow\Shapez2Multiplayer Lab'
$link = Get-Item -LiteralPath $local
if ($link.LinkType -ne 'Junction' -or @($link.Target)[0] -ne $base) { throw 'Missing isolated profile directory. Run Prepare-LocalPair.ps1 first.' }
$sessionId = [Guid]::NewGuid().ToString('N')
$session = Join-Path $root "sessions\$sessionId"
$game = [IO.File]::ReadAllText((Join-Path $root 'game-path.txt')).Trim()
$sim = ($RttMs -gt 0 -or $LossPermille -gt 0)
$roles = @('Host','Client')
$version = ''
foreach ($role in $roles) {
    $dir = Join-Path $root "twins\$role"
    $data = Join-Path $dir 'shapez 2_Data'
    $profile = Join-Path $base $role
    foreach ($path in @($dir, $data, "$data\Managed", $profile, "$profile\mods", "$data\boot.config", "$data\app.info")) {
        if ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Expected a private file or directory at $path" }
    }
    $app = Join-Path $dir 'shapez 2.exe'
    if (Get-Process -Name 'shapez 2' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $app }) {
        throw "The $role instance is already running."
    }
    if (((Get-Content -LiteralPath "$data\app.info") -join '/') -ne "Shapez2Multiplayer Lab/$role" -or
        (Select-String -Path "$data\boot.config" -Pattern '^single-instance=' -Quiet)) { throw "Unexpected player configuration in $dir" }
    $original = Get-Item -LiteralPath "$game\shapez 2_Data\Managed\Game.Core.dll"
    if ($original.LastWriteTimeUtc -gt (Get-Item -LiteralPath "$data\Managed\Game.Core.dll").LastWriteTimeUtc -or
        (Get-Item -LiteralPath "$game\UnityPlayer.dll").LastWriteTimeUtc -ne (Get-Item -LiteralPath "$dir\UnityPlayer.dll").LastWriteTimeUtc) {
        throw 'The installed game changed. Prepare new isolated copies before testing.'
    }
    foreach ($file in @($app,"$data\data.unity3d","$profile\mods\Shapez2LocalPair\Shapez2LocalPair.dll","$profile\mods\Shapez2Multiplayer\Shapez2Multiplayer.dll")) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing $file" }
    }
    $manifest = Get-Content -LiteralPath "$profile\mods\Shapez2Multiplayer\manifest.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($version -and $manifest.Version -ne $version) { throw 'Multiplayer versions do not match.' }
    $version = $manifest.Version
}
if (!$Manual -and (!(Test-Path -LiteralPath "$root\input.spz2" -PathType Leaf) -or !(Test-Path -LiteralPath "$root\uid.txt" -PathType Leaf))) {
    throw 'No input save. Use -Manual or provide a copied .spz2 save via Prepare-LocalPair.ps1.'
}
foreach ($p in $(if ($sim) { 7777,7778 } else { 7777 })) {
    $s = New-Object System.Net.Sockets.Socket([Net.Sockets.AddressFamily]::InterNetwork, [Net.Sockets.SocketType]::Dgram, [Net.Sockets.ProtocolType]::Udp)
    try {
        $s.ExclusiveAddressUse = $true
        $s.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Loopback,$p))
    } finally { $s.Dispose() }
}
Write-Output "Multiplayer $version   127.0.0.1   extra RTT $RttMs ms   loss $LossPermille/1000"
if ($CheckOnly) { return }
[void](New-Item $session -ItemType Directory)
$style = if ($Hidden) { 'Hidden' } else { 'Normal' }
$players = @{}
foreach ($role in $roles) {
    $dir = Join-Path $root "twins\$role"
    $log = Join-Path $session "$role.log"
    $options = "--disable-store-sdk --no-dynamic-content --mp-loopback -screen-fullscreen 0 -screen-width 1280 -screen-height 720 -logFile ""$log"""
    if (!$Manual) { $options += " --mp-pair=$sessionId" }
    if ($sim -and $role -eq 'Client') {
        $options += " --mp-loopback-port=7778 --mp-rtt=$RttMs --mp-loss=$LossPermille"
    }
    $players[$role] = Start-Process -FilePath "$dir\shapez 2.exe" -WorkingDirectory $dir -WindowStyle $style -ArgumentList $options -PassThru
    Write-Output "$role process $($players[$role].Id)   $log"
}
if ($Hidden) { return }

# Set titles only on these two freshly started windows. Do not steal focus.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PairWindow {
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    public static extern bool SetWindowText(IntPtr hwnd, string text);
    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
}
'@
Add-Type -AssemblyName System.Windows.Forms
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
foreach ($role in $roles) {
    $player = $players[$role]
    $until = [DateTime]::UtcNow.AddSeconds(50)
    # Unity recenters the window during startup. IntPtr.Zero is truthy in
    # PowerShell, so wait for an actual handle and for that move to finish.
    $log = Join-Path $session "$role.log"
    while (!$player.HasExited -and [DateTime]::UtcNow -lt $until) {
        $player.Refresh()
        if ($player.MainWindowHandle -ne [IntPtr]::Zero -and (Test-Path -LiteralPath $log) -and
            (Select-String -LiteralPath $log -Pattern '^Preloader::' -Quiet)) { break }
        Start-Sleep -Milliseconds 250
    }
    if ($player.HasExited) { throw "$role exited. See $session" }
    if ($player.MainWindowHandle -ne [IntPtr]::Zero) {
        [void][PairWindow]::SetWindowText($player.MainWindowHandle, "shapez 2 - $role (Local Pair)")
        $x = if ($role -eq 'Host') { 0 } else { [Math]::Max(0,$screen.Width-1296) }
        $y = if ($role -eq 'Host') { 0 } else { [Math]::Max(0,$screen.Height-759) }
        [void][PairWindow]::SetWindowPos($player.MainWindowHandle, [IntPtr]::Zero, $screen.X+$x, $screen.Y+$y, 0, 0, 0x15)
    }
}
