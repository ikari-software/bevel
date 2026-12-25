#!/usr/bin/env pwsh
# Installs an older Bevel, updates it to a newer one from a local feed, uninstalls it, and looks for leftovers.
#
#   pwsh packaging/test-install.ps1 -Old <vpk output of 0.9.1> -New <vpk output of 0.9.2>
#
# It really installs and deletes, settings included, so it only runs on a throwaway CI machine.
param([Parameter(Mandatory)][string]$Old, [Parameter(Mandatory)][string]$New)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This deletes the Bevel settings of whoever runs it. It only runs on a CI machine.' }

$config = Join-Path $HOME '.config/bevel'
$feed = Join-Path ([IO.Path]::GetTempPath()) 'update-feed'
$trace = Join-Path ([IO.Path]::GetTempPath()) 'bevel-restart.log'
$problems = [Collections.Generic.List[string]]::new()
function Check([bool]$ok, [string]$what) {
    Write-Host "$(if ($ok) { 'ok  ' } else { 'FAIL' })  $what"
    if (-not $ok) { $problems.Add($what) }
}
function Wait-For([scriptblock]$test, [int]$seconds) {
    $end = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $end) { if (& $test) { return $true }; Start-Sleep 1 }
    return [bool](& $test)
}

if ($IsWindows) {
    $root = Join-Path $env:LOCALAPPDATA 'BevelDesktop'
    $app = Join-Path $root 'current\Bevel.App.exe'; $ctl = Join-Path $root 'current\bevelctl.exe'
    $packages = Join-Path $root 'packages'
    $places = @($env:LOCALAPPDATA, $env:APPDATA, $env:TEMP, (Join-Path $env:TEMP '.net'), $HOME, (Join-Path $HOME '.config'),
        (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'), [Environment]::GetFolderPath('Desktop'))
    $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    function Get-Shell { @(Get-CimInstance Win32_Process -Filter "Name='Bevel.App.exe'" | ForEach-Object CommandLine) }
    function Start-Bevel { Start-Process $app }
    function Install-Old {
        $setup = (Get-ChildItem $Old -Filter '*-Setup.exe').FullName
        $p = Start-Process $setup -ArgumentList '--silent' -PassThru -Wait
        Check ($p.ExitCode -eq 0) "Setup.exe installs (exit $($p.ExitCode))"
    }
}
else {
    $apps = Join-Path $HOME 'Applications'
    $bundle = Join-Path $apps 'Bevel.app'
    $app = Join-Path $bundle 'Contents/MacOS/Bevel'; $ctl = Join-Path $bundle 'Contents/MacOS/bevelctl'
    $packages = Join-Path $HOME 'Library/Caches/velopack/BevelDesktop/packages'
    $places = @($HOME, "$HOME/.config", "$HOME/.net", "$HOME/Library/Caches", "$HOME/Library/Caches/velopack", "$HOME/Library/Logs",
        "$HOME/Library/Application Support", "$HOME/Library/LaunchAgents", "$HOME/Library/Preferences", [IO.Path]::GetTempPath())
    function Get-Shell { @(ps -axo args | Where-Object { $_ -like "$bundle/*" }) }
    function Start-Bevel { open $bundle }
    function Install-Old {
        New-Item -ItemType Directory -Force $apps | Out-Null
        ditto -x -k (Get-ChildItem $Old -Filter '*-Portable.zip').FullName $apps
        if (-not (Test-Path $bundle)) { Get-ChildItem $apps -Filter '*.app' | Select-Object -First 1 | Rename-Item -NewName 'Bevel.app' }
        Check (Test-Path $app) 'the app unpacks'
    }
}
function Get-Version { ((& $app --version | Out-String).Trim() -split '\s+' | Where-Object { $_ -match '^\d+\.\d+\.\d+' } | Select-Object -First 1) -replace '\+.*' }
function Test-Role([string]$role) { @(Get-Shell | Where-Object { $_ -match "--role=$role" }).Count -gt 0 }
function Get-Leftovers {
    $places | Where-Object { Test-Path $_ } | ForEach-Object { Get-ChildItem $_ -Force -ErrorAction SilentlyContinue } |
        Where-Object Name -Match 'bevel' | ForEach-Object FullName | Sort-Object -Unique
}

try {
    # Packing runs the program once, which leaves files that would hide real leftovers.
    Get-Leftovers | ForEach-Object { Remove-Item $_ -Recurse -Force }
    $before = @(Get-Leftovers)
    Check ($before.Count -eq 0) "the machine starts clean $($before -join ', ')"
    Copy-Item $New $feed -Recurse
    New-Item -ItemType Directory -Force $config | Out-Null
    @{ updateFeedUrl = $feed } | ConvertTo-Json | Set-Content (Join-Path $config 'settings.json')

    Write-Host '== Install'
    Install-Old
    Check ((Get-Version) -eq '0.9.1') "0.9.1 is installed (says '$(Get-Version)')"
    if (-not (Get-Shell)) { Start-Bevel }
    Check (Wait-For { (Test-Role core) -and (Test-Role taskbar) } 60) 'Bevel starts'

    Write-Host '== Update'
    $got = Wait-For { Test-Path (Join-Path $packages '*0.9.2*full.nupkg') } 180
    Check $got 'the update downloads'
    Start-Sleep 5
    & $ctl quit
    Check (Wait-For { -not (Get-Shell) } 40) 'Bevel quits when asked'
    Start-Bevel
    # Asking for the version while the files are swapped would run the program in the updater's way.
    Check (Wait-For { (Test-Role core) -and (Test-Role taskbar) } 120) 'Bevel starts again'
    Check ((Get-Version) -eq '0.9.2') "and is now 0.9.2 (says '$(Get-Version)')"

    Write-Host '== Uninstall'
    if ($IsWindows) { New-ItemProperty $runKey -Name Bevel -Value "`"$app`"" -Force | Out-Null }
    # Windows has no console for this program, so its output has to be piped.
    & $app --uninstall --dry-run | Out-Host
    Check ((Test-Role core) -and (Test-Path $config)) 'a dry run changes nothing'
    & $app --uninstall | Out-Host
    Check ($LASTEXITCODE -eq 0) "--uninstall succeeds (exit $LASTEXITCODE)"
    Check (Wait-For { -not (Get-Shell) } 20) 'nothing of Bevel is running'
    if ($IsWindows) {
        # What Settings > Apps runs.
        $p = Start-Process (Join-Path $root 'Update.exe') -ArgumentList '--uninstall', '--silent' -PassThru -Wait
        Check ($p.ExitCode -eq 0) "the Windows uninstaller succeeds (exit $($p.ExitCode))"
        Start-Sleep 5
        Check (-not (Get-Item $runKey).GetValue('Bevel')) 'the sign-in entry is gone'
        Check (-not (Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall' -ErrorAction SilentlyContinue |
            Where-Object PSChildName -Match 'Bevel')) 'Settings > Apps no longer lists it'
    }
    else { Remove-Item $bundle -Recurse -Force }
    $left = @(Get-Leftovers | Where-Object { $_ -notin $before })
    Check ($left.Count -eq 0) "nothing is left behind $($left -join ', ')"
}
finally {
    if ($problems.Count) {
        Write-Host '== Log'
        if (Test-Path $trace) { Get-Content $trace -Tail 60 }
        Get-Shell
    }
}
if ($problems.Count) { Write-Host "::error::$($problems -join '; ')"; exit 1 }
