[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$backup = Join-Path $env:LOCALAPPDATA 'OrcaPowerManager\task-backup'
$manifestPath = Join-Path $backup 'manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw "Backup manifest not found: $manifestPath" }
$manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
foreach ($name in @('OrcaPowerManagerStartup', 'OrcaPowerManagerWake')) {
    Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue
    if ($manifest.$name) {
        $xmlPath = Join-Path $backup "$name.xml"
        if (-not (Test-Path -LiteralPath $xmlPath)) { throw "Backup XML missing: $xmlPath" }
        Register-ScheduledTask -TaskName $name -Xml (Get-Content -Raw -LiteralPath $xmlPath) -Force | Out-Null
    }
}
Write-Output 'OpenBot power manager tasks removed; previous definitions were restored where present.'
