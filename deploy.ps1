<#
.SYNOPSIS
  Build, install, and promote AgentGrid. One install root, two named channels.

.DESCRIPTION
  Desktop\AgentGrid\
    stable\   the live fleet. Desktop AgentGrid.lnk points here. profile "stable"
    dev\      the build under test. profile "dev"

  Windows will not let you overwrite a RUNNING exe, but it will let you rename
  one. That is the whole trick: an in-use file is renamed into _old\ and the new
  build is copied into the same directory. So a channel can be reinstalled while
  it is running -- the new build takes effect the next time it is launched --
  and no deploy ever has to invent a new folder to escape a file lock. Folders
  that nobody can tell apart are how the A/B mess started.

  Both channels share one config, exactly as a single install always did. What
  they must NOT share is the build-token coordinator role: a cross-process lock
  lets exactly one instance grant tokens for a given project, and the other shows
  that project read-only. Running dev alongside stable is safe by construction.

  Each install carries a `channel` file naming itself, which the app puts in its
  title bar. Two AgentGrid windows are always tellable apart.

.PARAMETER Command
  dev      Build the working tree and install it to the dev channel.
  stable   Build the working tree and install it directly to stable.
  promote  Copy the dev channel's binaries into stable byte-for-byte. No rebuild:
           the artifact you tested is the artifact that ships.
  status   Show what is installed in each channel and what is running.

.EXAMPLE
  ./deploy.ps1 dev        # test a change while the fleet keeps running in stable
  ./deploy.ps1 promote    # dev proved out -- ship those exact bytes to stable
  ./deploy.ps1 status
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('dev', 'stable', 'promote', 'status')]
    [string]$Command = 'status'
)

$ErrorActionPreference = 'Stop'

$Root       = Join-Path ([Environment]::GetFolderPath('Desktop')) 'AgentGrid'
$Channels   = @{ stable = (Join-Path $Root 'stable'); dev = (Join-Path $Root 'dev') }
$OldDir     = Join-Path $Root '_old'
$Project    = Join-Path $PSScriptRoot 'AgentGrid\AgentGrid.csproj'
$DesktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'AgentGrid.lnk'

function Get-InstalledVersion($dir) {
    $dll = Join-Path $dir 'AgentGrid.dll'
    if (-not (Test-Path $dll)) { return '(not installed)' }
    # ProductVersion is the assembly's InformationalVersion: "1.1.0+20260714-0930".
    (Get-Item $dll).VersionInfo.ProductVersion
}

function Get-RunningInstances {
    Get-Process AgentGrid -ErrorAction SilentlyContinue |
        Select-Object Id, Path, @{ n = 'Title'; e = { $_.MainWindowTitle } }
}

# Purge what we can; anything still locked stays for the next deploy to collect.
function Clear-Old {
    if (-not (Test-Path $OldDir)) { return }
    try { Remove-Item $OldDir -Recurse -Force -ErrorAction Stop }
    catch { Write-Host "  (leftovers still locked in _old\, will clear on a later deploy)" -ForegroundColor DarkGray }
}

# Copy over an install, renaming any in-use file aside instead of failing.
function Install-Files($from, $to) {
    New-Item -ItemType Directory -Force -Path $to | Out-Null
    $displaced = 0

    foreach ($src in Get-ChildItem $from -File) {
        $dst = Join-Path $to $src.Name
        try {
            Copy-Item $src.FullName $dst -Force -ErrorAction Stop
        }
        catch [System.IO.IOException] {
            # In use by a running instance: rename it out of the way and retry.
            # The running process keeps its open handle; renaming does not disturb it.
            New-Item -ItemType Directory -Force -Path $OldDir | Out-Null
            $parked = Join-Path $OldDir ("{0}.{1}.{2}" -f $src.Name, (Split-Path $to -Leaf), [guid]::NewGuid().ToString('N').Substring(0, 6))
            Move-Item $dst $parked -Force
            Copy-Item $src.FullName $dst -Force
            $displaced++
        }
    }

    if ($displaced -gt 0) {
        Write-Host "  $displaced file(s) were in use and were replaced; the running instance keeps the old build until you relaunch it." -ForegroundColor Yellow
    }
}

# Legacy flat layout: AgentGrid.exe et al sitting directly in the install root,
# from before channels existed.
function Move-LegacyLayoutAside {
    $stray = Get-ChildItem $Root -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.exe', '.dll', '.pdb', '.json' }
    if (-not $stray) { return }

    # Renaming an in-use exe is legal and does not disturb the running process --
    # but the flat layout is what the live fleet host runs from, and tidiness is
    # not worth any risk to a window full of working agents. Leave it be; a later
    # deploy collects it once that instance has exited.
    $live = Get-RunningInstances | Where-Object { (Split-Path $_.Path -Parent) -eq $Root }
    if ($live) {
        Write-Host "Leaving the old flat layout in place: pid $($live.Id -join ', ') is running from it." -ForegroundColor DarkGray
        Write-Host "  It will be cleared by the next deploy after that instance exits." -ForegroundColor DarkGray
        return
    }

    Write-Host "Clearing the old flat layout out of $Root ..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Force -Path $OldDir | Out-Null
    foreach ($f in $stray) {
        try { Move-Item $f.FullName (Join-Path $OldDir $f.Name) -Force -ErrorAction Stop }
        catch { Write-Host "  could not move $($f.Name) (in use); it will clear on a later deploy" -ForegroundColor DarkGray }
    }
}

function Set-Shortcut($lnk, $target, $arguments) {
    $shell = New-Object -ComObject WScript.Shell
    $s = $shell.CreateShortcut($lnk)
    $s.TargetPath       = $target
    $s.Arguments        = $arguments
    $s.WorkingDirectory = Split-Path $target -Parent
    $s.IconLocation     = $target
    $s.Save()
}

function Invoke-Install($channel) {
    $dest = $Channels[$channel]

    Clear-Old
    Move-LegacyLayoutAside

    $staging = Join-Path ([System.IO.Path]::GetTempPath()) ("agentgrid-publish-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
    Write-Host "Building $channel ..." -ForegroundColor Cyan
    dotnet publish $Project -c Release -o $staging --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "publish failed" }

    # The install names itself, so the title bar can too.
    Set-Content -Path (Join-Path $staging 'channel') -Value $channel -NoNewline -Encoding ascii

    Install-Files $staging $dest
    Remove-Item $staging -Recurse -Force

    Set-Shortcut (Join-Path $Root "AgentGrid ($channel).lnk") (Join-Path $dest 'AgentGrid.exe') ''
    if ($channel -eq 'stable') { Set-Shortcut $DesktopLnk (Join-Path $dest 'AgentGrid.exe') '' }

    Write-Host "Installed $channel -> $dest" -ForegroundColor Green
    Write-Host "  version: $(Get-InstalledVersion $dest)"
}

function Invoke-Promote {
    $devDir    = $Channels['dev']
    $stableDir = $Channels['stable']

    if (-not (Test-Path (Join-Path $devDir 'AgentGrid.dll'))) {
        throw "nothing installed in dev -- run ./deploy.ps1 dev first"
    }

    $version = Get-InstalledVersion $devDir
    Write-Host "Promoting dev -> stable (no rebuild)" -ForegroundColor Cyan
    Write-Host "  $version"

    Clear-Old
    Install-Files $devDir $stableDir

    # The bytes came from dev; the install is stable and must say so.
    Set-Content -Path (Join-Path $stableDir 'channel') -Value 'stable' -NoNewline -Encoding ascii
    Set-Shortcut $DesktopLnk (Join-Path $stableDir 'AgentGrid.exe') ''

    Write-Host "Promoted. Relaunch stable at your next fleet pause to pick it up." -ForegroundColor Green
}

function Invoke-Status {
    Write-Host "Install root: $Root"
    Write-Host ""
    Write-Host "Channels:" -ForegroundColor Cyan
    foreach ($c in 'stable', 'dev') {
        "{0,-8} {1}" -f $c, (Get-InstalledVersion $Channels[$c]) | Write-Host
    }

    Write-Host ""
    Write-Host "Running:" -ForegroundColor Cyan
    $running = Get-RunningInstances
    if (-not $running) { Write-Host "  (none)" }
    else { $running | ForEach-Object { "  pid {0,-6} {1}`n           {2}" -f $_.Id, $_.Title, $_.Path | Write-Host } }
}

switch ($Command) {
    'dev'     { Invoke-Install 'dev' }
    'stable'  { Invoke-Install 'stable' }
    'promote' { Invoke-Promote }
    'status'  { Invoke-Status }
}
