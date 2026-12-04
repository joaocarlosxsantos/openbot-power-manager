[CmdletBinding()]
param(
    [string]$BackupDirectory = (Join-Path $env:LOCALAPPDATA 'OrcaPowerManager\task-backup'),
    [string]$TaskCmdletPrefix = ''
)

$ErrorActionPreference = 'Stop'
$taskNames = @('OpenBotPowerManagerStartup', 'OpenBotPowerManagerWake')
$marker = 'OpenBot power manager v1'

function Invoke-TaskCommand([string]$Name, [hashtable]$Arguments) {
    $commandName = "$TaskCmdletPrefix$Name"
    if ($TaskCmdletPrefix) {
        $command = Get-Command -Name $commandName -CommandType Function -ErrorAction Stop
    } else {
        $command = Get-Command -Name $commandName -CommandType Cmdlet -ErrorAction Stop
    }
    & $command @Arguments
}

function Get-ExistingTaskXml([string]$Name) {
    $task = Invoke-TaskCommand 'Get-ScheduledTask' @{ TaskName = $Name; ErrorAction = 'SilentlyContinue' }
    if ($null -eq $task) { return $null }
    $xml = [string](Invoke-TaskCommand 'Export-ScheduledTask' @{ TaskName = $Name })
    if ([string]::IsNullOrWhiteSpace($xml)) { throw "Export of task $Name returned empty XML." }
    return $xml
}

function Register-TaskXml([string]$Name, [string]$Xml) {
    [void](Invoke-TaskCommand 'Register-ScheduledTask' @{ TaskName = $Name; Xml = $Xml; Force = $true })
}

function Remove-Task([string]$Name) {
    [void](Invoke-TaskCommand 'Unregister-ScheduledTask' @{ TaskName = $Name; Confirm = $false; ErrorAction = 'SilentlyContinue' })
}

$manifestPath = Join-Path $BackupDirectory 'manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw "Backup manifest not found: $manifestPath" }
$manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
if ($manifest.version -ne 1 -or $null -eq $manifest.tasks) { throw 'Backup manifest is invalid; no tasks were changed.' }

# Validate the complete backup before querying or mutating any task.
$restore = @{}
foreach ($name in $taskNames) {
    $entry = $manifest.tasks.$name
    if ($null -eq $entry -or $entry.existed -isnot [bool]) { throw "Manifest entry for $name is invalid; no tasks were changed." }
    if ($entry.existed) {
        $xmlPath = Join-Path $BackupDirectory "$name.xml"
        if (-not (Test-Path -LiteralPath $xmlPath)) { throw "Backup XML missing: $xmlPath. No tasks were changed." }
        $xml = Get-Content -Raw -LiteralPath $xmlPath
        try { [xml]$xml | Out-Null } catch { throw "Backup XML invalid for $name. No tasks were changed." }
        $restore[$name] = $xml
    } else { $restore[$name] = $null }
}

# Snapshot and validate ownership for both current tasks before the first mutation.
$before = @{}
foreach ($name in $taskNames) {
    $before[$name] = Get-ExistingTaskXml $name
    if ($null -ne $before[$name]) {
        try { [xml]$currentXml = $before[$name] }
        catch { throw "Current task XML invalid for $name; no tasks were changed." }
        $description = $currentXml.SelectSingleNode("/*[local-name()='Task']/*[local-name()='RegistrationInfo']/*[local-name()='Description']")
        $matchesBackup = $false
        if ($null -ne $restore[$name]) {
            try { [xml]$backupXml = $restore[$name] }
            catch { throw "Backup XML invalid for $name; no tasks were changed." }
            $matchesBackup = $currentXml.OuterXml -ceq $backupXml.OuterXml
        }
        if (($null -eq $description -or $description.InnerText -ne $marker) -and -not $matchesBackup) {
            throw "Refusing to remove task not owned by this manager: $name"
        }
    }
}

try {
    foreach ($name in $taskNames) {
        if ($null -ne $before[$name]) { Remove-Task $name }
        if ($null -ne $restore[$name]) { Register-TaskXml $name $restore[$name] }
    }
} catch {
    $uninstallError = $_
    foreach ($name in $taskNames) {
        try {
            if ($null -eq $before[$name]) { Remove-Task $name }
            else { Register-TaskXml $name $before[$name] }
        } catch { Write-Warning "Rollback of $name failed: $($_.Exception.GetType().Name)" }
    }
    throw $uninstallError
}

Write-Output 'OpenBot tasks removed and prior definitions restored. Backup files were retained.'
