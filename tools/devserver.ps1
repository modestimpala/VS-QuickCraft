<#
  Headless VS dev server for Quick Craft (data in <repo>/devserver, port 42422).
  Default: boot, run the -Commands once ready, then /stop. Prints only relevant log lines.
    powershell -File tools/devserver.ps1                       # smoke test
    powershell -File tools/devserver.ps1 -Commands '/quickcraft version','/time'
    powershell -File tools/devserver.ps1 -KeepRunning          # leave it up for a client to join (localhost:42422)
  Deploy a fresh build first with:  build.bat --target=Deploy
#>
param(
    [string[]]$Commands = @('/quickcraft version', '/quickcraft selftest'),
    [int]$TimeoutSec = 600,
    [switch]$KeepRunning,
    [switch]$Verbose,
    # Another world: its save name under devserver\Saves (made if missing), with an optional seed and world settings
    # ("landcover=0.6;oceanscale=5") used when it is created. serverconfig.json is restored afterwards.
    [string]$World = '',
    [string]$Seed = '',
    [string]$WorldConfig = '',
    # World height for a world being created (the server's MapSizeY; 0 = leave it)
    [int]$Height = 0,
    # Keep the server up after the commands until an output line matches this (then stop), for slow jobs
    [string]$WaitFor = ''
)

# `powershell -File` passes an array argument as one comma-joined string; split it back into commands.
$Commands = @($Commands | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
# selftests may report a little later (checks that wait for chunks to generate): stop on the report
if (-not $WaitFor -and ($Commands | Where-Object { $_ -match 'selftest' })) { $WaitFor = 'Selftest (passed|FAILED)' }
$root = Split-Path $PSScriptRoot -Parent
$game = if ($env:VSHEARTH_GAME) { $env:VSHEARTH_GAME } else { Join-Path $env:APPDATA 'Vintagestory' }
$data = Join-Path $root 'devserver'
New-Item -ItemType Directory -Force -Path $data | Out-Null

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = Join-Path $game 'VintagestoryServer.exe'
$psi.Arguments = "--dataPath `"$data`" --port 42422"
$cfgFile = Join-Path $data 'serverconfig.json'
$cfgBackup = "$cfgFile.devserver-bak"
if ($World) {
    if (Test-Path $cfgFile) { Copy-Item $cfgFile $cfgBackup -Force }
    $save = (Join-Path $data "Saves\$World.vcdbs") -replace '\\', '/'
    $wc = @()
    foreach ($kv in ($WorldConfig -split ';' | Where-Object { $_ -match '=' })) {
        $k, $v = $kv -split '=', 2
        $v = $v.Trim()
        if ($v -eq 'true' -or $v -eq 'false') { $wc += "$($k.Trim()): $v" } else { $wc += "$($k.Trim()): '$v'" }
    }
    $json = "{ WorldConfig: { SaveFileLocation: '$save', WorldName: '$World'"
    if ($Seed) { $json += ", Seed: '$Seed'" }
    if ($wc.Count) { $json += ", WorldConfiguration: { $($wc -join ', ') }" }
    $json += ' }'
    if ($Height -gt 0) { $json += ", MapSizeY: $Height" }
    $json += ' }'
    $psi.Arguments += " --withconfig=`"$json`""
    Write-Output "World $World ($save) $json"
}
$psi.WorkingDirectory = $game
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true

$p = [System.Diagnostics.Process]::Start($psi)
$deadline = (Get-Date).AddSeconds($TimeoutSec)
$ready = $false
$sawError = $false
$interesting = 'quickcraft|selftest|\[Error\]|\[Fatal\]|Exception|now running|Stopping|Mod .* (failed|disabled)|Failed'

while (-not $p.StandardOutput.EndOfStream) {
    $line = $p.StandardOutput.ReadLine()
    if ($Verbose -or $line -match $interesting) { Write-Output $line }
    if ($line -match '\[(Server |Client )?(Error|Fatal)\]|Exception|Selftest FAILED') { $sawError = $true }

    if (-not $ready -and $line -match 'now running') {
        $ready = $true
        # the console reader merges lines that arrive together, so pace them
        foreach ($c in $Commands) { $p.StandardInput.WriteLine($c); Start-Sleep -Milliseconds 1500 }
        if (-not $KeepRunning -and -not $WaitFor) { Start-Sleep -Seconds 2; $p.StandardInput.WriteLine('/stop') }
    }
    elseif ($ready -and $WaitFor -and -not $KeepRunning -and $line -match $WaitFor) {
        Write-Output $line
        Start-Sleep -Seconds 1; $p.StandardInput.WriteLine('/stop'); $WaitFor = ''
    }
    elseif ($ready -and $WaitFor -and -not $KeepRunning -and $line -match "No selftest '") {
        # a misspelt suite name never reports: say so and stop instead of waiting out the timeout
        Write-Output $line
        $sawError = $true
        Start-Sleep -Seconds 1; $p.StandardInput.WriteLine('/stop'); $WaitFor = ''
    }
    if ((Get-Date) -gt $deadline) {
        Write-Output "== TIMEOUT after $TimeoutSec s, killing server =="
        $p.Kill()
        if ($World -and (Test-Path $cfgBackup)) { Start-Sleep -Seconds 1; Move-Item $cfgBackup $cfgFile -Force }
        exit 2
    }
}
$p.WaitForExit()
if ($World -and (Test-Path $cfgBackup)) { Move-Item $cfgBackup $cfgFile -Force }
if (-not $ready) { Write-Output '== Server never reached ready state =='; exit 3 }
if ($sawError) { Write-Output "== Finished with errors (see $data\Logs) =="; exit 1 }
Write-Output '== OK =='
exit 0
