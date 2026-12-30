# Isolated Windows runner only. Never overwrite an existing local AvaStudio profile.
$ErrorActionPreference = 'Stop'
$profilePath = Join-Path $env:LOCALAPPDATA 'AvaStudio'
if (!$IsWindows -or !$env:GITHUB_ACTIONS -or (Test-Path $profilePath)) {
    throw 'Use a clean Windows Actions runner for the playback smoke test.'
}
New-Item $profilePath -ItemType Directory | Out-Null
$history = Join-Path $profilePath 'recent.json'
$settings = Join-Path $profilePath 'settings.json'
$log = Join-Path $profilePath 'logs/crash.log'
$clip = (Resolve-Path ./AvaStudio.Tests/Fixtures/colors.mp4).Path
$hdClip = (Resolve-Path ./AvaStudio.Tests/Fixtures/colors-1080p.mkv).Path

# Sample only the center of our own video window. The synthetic fixture continuously
# rotates hue, so advancing playback time with a black/frozen surface must fail.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class VideoProbe
{
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hwnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hwnd, int msg, int key, IntPtr data);

    public static void Key(IntPtr hwnd, int key)
    {
        PostMessageW(hwnd, 0x100, key, (IntPtr)1);
        PostMessageW(hwnd, 0x101, key, (IntPtr)unchecked((int)0xc0000001));
    }

    public static string Size(IntPtr hwnd)
    {
        GetClientRect(hwnd, out var rect);
        return rect.Right + "x" + rect.Bottom;
    }

    public static uint Sample(IntPtr hwnd)
    {
        if (!GetClientRect(hwnd, out var rect)) throw new InvalidOperationException("Missing video window");
        var p = new Point { X = rect.Right * 53 / 100, Y = rect.Bottom / 2 };
        if (!ClientToScreen(hwnd, ref p)) throw new InvalidOperationException("Invalid client area");
        var dc = GetDC(IntPtr.Zero);
        try { return GetPixel(dc, p.X, p.Y); }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }
}
'@

function Read-History {
    # AvaStudio atomically replaces recent.json. A Get-Content handle without
    # FILE_SHARE_DELETE can prevent the very update this test is waiting for.
    $stream = [IO.File]::Open($history, [IO.FileMode]::Open, [IO.FileAccess]::Read,
        ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    try {
        $reader = [IO.StreamReader]::new($stream)
        try { return $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    } finally {
        $stream.Dispose()
    }
}

function Wait-ForVideo($window, $mode, $timer) {
    # Separate cold shader compilation from steady playback. The grid is always
    # colored. Wait for two distinct colored pixels, with a hard time limit.
    $first = $null
    $wait = [Diagnostics.Stopwatch]::StartNew()
    while ($wait.Elapsed.TotalSeconds -lt 5) {
        $pixel = [VideoProbe]::Sample($window)
        $rgb = @(($pixel -band 255), (($pixel -shr 8) -band 255), (($pixel -shr 16) -band 255))
        if (($rgb | Measure-Object -Maximum).Maximum - ($rgb | Measure-Object -Minimum).Minimum -gt 25) {
            if ($null -ne $first -and $pixel -ne $first) {
                Write-Host "$mode visible motion after $($timer.ElapsedMilliseconds) ms"
                return
            }
            $first = $pixel
        }
        Start-Sleep -Milliseconds 50
    }
    throw "$mode missing first frames"
}

function Test-Pause($app, $mode) {
    $window = $app.MainWindowHandle
    [VideoProbe]::Key($window, 0x4b) # K
    Start-Sleep -Milliseconds 450
    if (![VideoProbe]::MoveWindow($window, 10, 10, 814, 535, $true)) { throw 'Cannot resize paused player' }
    Start-Sleep -Milliseconds 500
    $still = [VideoProbe]::Sample($window)
    Start-Sleep -Milliseconds 350
    if ($still -eq [uint32]::MaxValue -or ($still -band 0xf0f0f0) -eq 0 -or
        $still -ne [VideoProbe]::Sample($window)) {
        $script:badPictures += "$mode missing stable pause frame"
    }
    [VideoProbe]::Key($window, 0x4b)
    Start-Sleep -Milliseconds 200
    Measure-Picture $app "$mode resume" 1
}

function Measure-Picture($app, $stage, $seconds) {
    $window = $app.MainWindowHandle
    $colors = [System.Collections.Generic.HashSet[uint32]]::new()
    $app.Refresh()
    $cpu = $app.TotalProcessorTime
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $black = 0
    $samples = 0
    while ($timer.Elapsed.TotalSeconds -lt $seconds) {
        $pixel = [VideoProbe]::Sample($window)
        if ($pixel -eq [uint32]::MaxValue) { throw 'Unable to read the player window' }
        if (($pixel -band 0xf0f0f0) -eq 0) { $black++ }
        $null = $colors.Add($pixel)
        $samples++
        Start-Sleep -Milliseconds 55
    }
    $app.Refresh()
    $load = [Math]::Round(($app.TotalProcessorTime - $cpu).TotalSeconds * 100 / $timer.Elapsed.TotalSeconds, 1)
    $rss = [Math]::Round($app.WorkingSet64 / 1MB, 1)
    $size = [VideoProbe]::Size($window)
    Write-Host "$stage $size samples=$samples colors=$($colors.Count) black=$black CPU=$load% RSS=$rss MiB"
    if ($colors.Count -lt 4 -or $black -gt 1) { $script:badPictures += $stage }
}

$script:badPictures = @()
$env:AVASTUDIO_VIDEO_LOG = '1'
$videoLog = Join-Path $profilePath 'logs/video.log'
foreach ($mode in 'default', 'shared', 'software', 'quality', 'raster') {
    # A hosted runner normally has no physical GPU. Force the AwAUI D3D11 backend
    # for the shared texture checks so WARP also exercises the real DXGI interop.
    $env:AWAUI_RENDERER = switch ($mode) {
        'default' { $null }
        'raster'  { 'software' }
        default   { 'd3d11' }
    }
    $options = switch ($mode) {
        'default'  { @{} }
        'shared'   { @{ UseNativeVideoRendering = $true } } # 1.0.3 migration
        'quality'  { @{ UseGpuVideoRendering = $true } }
        'software' { @{ VideoRendering = 'Software' } }
        'raster'   { @{} }
    }
    $options | ConvertTo-Json | Set-Content $settings
    if (Test-Path $videoLog) { Clear-Content $videoLog }
    # Exercise a real resolution and codec change on both the default and
    # shared texture paths. The second clip is visible during F11 and restore.
    $mixed = $mode -in 'default', 'shared'
    $paths = foreach ($i in 1..3) {
        $source = if ($mixed -and $i -eq 2) { $hdClip } else { $clip }
        $copy = Join-Path $env:RUNNER_TEMP "$mode clip $i$([IO.Path]::GetExtension($source))"
        Copy-Item $source $copy
        $copy
    }
    $files = ($paths | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $app = Start-Process -FilePath ./artifacts/desktop/AvaStudio.Desktop.exe -ArgumentList $files -PassThru
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 150
            $app.Refresh()
            if ($app.HasExited -or $timer.Elapsed.TotalSeconds -gt 40) { throw "No playback in $mode mode" }
        } until ($app.MainWindowHandle -ne 0 -and (Test-Path $history) -and
            (Read-History).Items[0].Path -eq $paths[0])
        if (!$app.WaitForInputIdle(15000)) { throw 'Window did not become responsive' }
        $window = $app.MainWindowHandle
        if (![VideoProbe]::MoveWindow($window, 10, 10, 960, 620, $true)) { throw 'Cannot move player' }
        Wait-ForVideo $window $mode $timer
        Start-Sleep -Milliseconds 300
        Measure-Picture $app "$mode window" 3
        if (![VideoProbe]::MoveWindow($window, 10, 10, 690, 480, $true)) { throw 'Cannot resize player' }
        Start-Sleep -Milliseconds 250
        Measure-Picture $app "$mode resize" 1.2
        $normal = [VideoProbe]::Size($window)
        [VideoProbe]::Key($window, 0x7a) # F11
        Start-Sleep -Milliseconds 750
        Measure-Picture $app "$mode fullscreen" 2
        if ([VideoProbe]::Size($window) -eq $normal) { $script:badPictures += "$mode did not enter fullscreen" }
        [VideoProbe]::Key($window, 0x7a)
        Start-Sleep -Milliseconds 400
        Measure-Picture $app "$mode restore" 2
        if ([VideoProbe]::Size($window) -ne $normal) { $script:badPictures += "$mode did not restore" }
        do {
            Start-Sleep -Milliseconds 200
            $items = (Read-History).Items
            if ($app.HasExited -or $timer.Elapsed.TotalSeconds -gt 35) {
                throw "$mode playback stalled. Last recorded clip was $([IO.Path]::GetFileName($items[0].Path))"
            }
        } until ($items[0].Path -eq $paths[2])
        for ($i = 0; $i -lt 3; $i++) {
            if ($items[$i].Path -ne $paths[2 - $i] -or $items[$i].Duration -ne '00:00:06') {
                throw 'Unexpected playback order or duration'
            }
        }
        Write-Host "Verified playback of all three clips in $mode mode"
        Start-Sleep -Milliseconds 650
        Test-Pause $app $mode
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(20000)) { throw 'Window did not close' }
        if ($app.ExitCode -ne 0) { throw "Unexpected exit code $($app.ExitCode)" }
    } finally {
        if (!$app.HasExited) { $app.Kill() }
        $app.Dispose()
        if (Test-Path $videoLog) {
            $diagnostics = Get-Content $videoLog -Raw
            Write-Host $diagnostics
            $expected = switch ($mode) {
                'default'  { 'present (bitmap|d3d11)' }
                'software' { 'present bitmap' }
                'raster'   { 'present bitmap' }
                default    { 'present d3d11' }
            }
            if ($diagnostics -notmatch $expected -or $diagnostics -match 'fallback:') {
                $script:badPictures += "$mode unexpected rendering path"
            }
            if ($mixed -and $diagnostics -notmatch 'video 1920x1080 ') {
                $script:badPictures += "$mode missing HEVC video"
            }
            if ($mode -eq 'software' -and $diagnostics -notmatch 'hwdec=no') {
                $script:badPictures += "$mode missing CPU decode"
            }
            if ($mode -eq 'default' -and $diagnostics -match 'adapter 1414:008C' -and
                $diagnostics -notmatch 'present bitmap') {
                $script:badPictures += "$mode unexpected GPU emulation"
            }
        } else {
            $script:badPictures += "$mode no frames presented"
        }
        if (Test-Path $log) {
            Get-Content $log -Tail 25
            throw 'AvaStudio logged an unhandled exception'
        }
    }
}
if ($script:badPictures.Count) { throw "Missing motion in $script:badPictures" }
