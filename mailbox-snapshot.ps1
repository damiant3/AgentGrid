<#
.SYNOPSIS
  Save and restore the fleet's coordination mailboxes across an AgentGrid restart.

.DESCRIPTION
  Only needed to cross ONE boundary: restarting an AgentGrid older than CL 7942,
  whose OnClosed wiped every mailbox (deleting the outstanding build-grant and
  every queued build-request). From 7942 on, shutdown leaves the mailbox alone and
  the next coordinator adopts the grant and re-admits the requests by itself --
  at which point this script has no reason to exist. Delete it then.

  Coordinator lock files are deliberately NOT restored: the lock is a live handle
  held by a running process, and a stale one on disk means nothing.

.EXAMPLE
  ./mailbox-snapshot.ps1 save        # BEFORE closing AgentGrid
  ./mailbox-snapshot.ps1 restore     # AFTER the new build is up
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)][ValidateSet('save', 'restore', 'show')]
    [string]$Command = 'show',

    [string]$SidecarRoot = 'D:\Projects\.agentgrid'
)

$ErrorActionPreference = 'Stop'
$Snapshot = Join-Path $SidecarRoot '_snapshot'

# The protocol files, and nothing else. status.json is the agent's to write and
# init-prompt.txt is not protocol.
$Protocol = 'build-request*', 'build-grant', 'build-complete*'

function Get-ProtocolFiles {
    Get-ChildItem $SidecarRoot -Directory |
        Where-Object { $_.Name -ne '_snapshot' } |
        ForEach-Object {
            $agent = $_.Name
            foreach ($pattern in $Protocol) {
                Get-ChildItem $_.FullName -Filter $pattern -File -ErrorAction SilentlyContinue |
                    ForEach-Object { [PSCustomObject]@{ Agent = $agent; File = $_ } }
            }
        }
}

switch ($Command) {
    'save' {
        if (Test-Path $Snapshot) { Remove-Item $Snapshot -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $Snapshot | Out-Null

        $saved = 0
        foreach ($item in Get-ProtocolFiles) {
            $dest = Join-Path $Snapshot $item.Agent
            New-Item -ItemType Directory -Force -Path $dest | Out-Null
            # Copy, preserving write time: the coordinator now orders the queue by
            # the request file's timestamp, so a restore that stamps them all with
            # "now" would scramble the very order this is meant to protect.
            $target = Join-Path $dest $item.File.Name
            Copy-Item $item.File.FullName $target -Force
            (Get-Item $target).LastWriteTimeUtc = $item.File.LastWriteTimeUtc
            "  saved  $($item.Agent)/$($item.File.Name)"
            $saved++
        }
        Write-Host "$saved protocol file(s) saved to $Snapshot" -ForegroundColor Green
        Write-Host "Now close AgentGrid, promote, relaunch, then: ./mailbox-snapshot.ps1 restore"
    }

    'restore' {
        if (-not (Test-Path $Snapshot)) { throw "no snapshot at $Snapshot" }

        $restored = 0
        foreach ($dir in Get-ChildItem $Snapshot -Directory) {
            $dest = Join-Path $SidecarRoot $dir.Name
            if (-not (Test-Path $dest)) { New-Item -ItemType Directory -Force -Path $dest | Out-Null }
            foreach ($file in Get-ChildItem $dir.FullName -File) {
                $target = Join-Path $dest $file.Name
                Copy-Item $file.FullName $target -Force
                (Get-Item $target).LastWriteTimeUtc = $file.LastWriteTimeUtc
                "  restored  $($dir.Name)/$($file.Name)"
                $restored++
            }
        }
        Write-Host "$restored protocol file(s) restored. The coordinator picks them up within a second." -ForegroundColor Green
    }

    'show' {
        Write-Host "Live mailboxes under $SidecarRoot" -ForegroundColor Cyan
        foreach ($item in Get-ProtocolFiles) {
            "  {0,-8} {1,-22} {2}" -f $item.Agent, $item.File.Name, $item.File.LastWriteTime | Write-Host
        }
        if (Test-Path $Snapshot) { Write-Host "`nA snapshot exists at $Snapshot" -ForegroundColor Yellow }
    }
}
