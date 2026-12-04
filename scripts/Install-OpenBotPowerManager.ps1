[CmdletBinding()]
param(
    [string]$Executable = (Join-Path $PSScriptRoot '..\src\OrcaPowerManager\bin\Release\net8.0-windows\OrcaPowerManager.exe'),
    [string]$BackupDirectory = (Join-Path $env:LOCALAPPDATA 'OrcaPowerManager\task-backup'),
    [string]$TaskCmdletPrefix = ''
)

$ErrorActionPreference = 'Stop'
$startupName = 'OpenBotPowerManagerStartup'
$wakeName = 'OpenBotPowerManagerWake'
$taskNames = @($startupName, $wakeName)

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

function Assert-ManagerTask([string]$Name, [string]$Xml) {
    if ([string]::IsNullOrWhiteSpace($Xml)) { return }
    try { [xml]$document = $Xml } catch { throw "Task $Name has invalid XML; refusing to replace it." }
    $description = $document.SelectSingleNode("/*[local-name()='Task']/*[local-name()='RegistrationInfo']/*[local-name()='Description']")
    if ($null -ne $description -and $description.InnerText -eq 'OpenBot power manager v1') { return }
    $backupPath = Join-Path $BackupDirectory "$Name.xml"
    if ($manifest.tasks.$Name.existed -and (Test-Path -LiteralPath $backupPath)) {
        try { [xml]$original = Get-Content -Raw -LiteralPath $backupPath }
        catch { throw "Backup XML for $Name is invalid; refusing to replace the task." }
        if ($document.OuterXml -ceq $original.OuterXml) { return }
    }
    throw "Refusing to replace task not owned by this manager or matching its preserved backup: $Name (backupExists=$($manifest.tasks.$Name.existed), backupFile=$(Test-Path -LiteralPath $backupPath))"
}

function Register-TaskXml([string]$Name, [string]$Xml) {
    [void](Invoke-TaskCommand 'Register-ScheduledTask' @{ TaskName = $Name; Xml = $Xml; Force = $true })
}

function Remove-Task([string]$Name) {
    [void](Invoke-TaskCommand 'Unregister-ScheduledTask' @{ TaskName = $Name; Confirm = $false; ErrorAction = 'SilentlyContinue' })
}

function Get-TaskDefinition([string]$Name, [string]$Exe, [string]$User) {
    $ns = 'http://schemas.microsoft.com/windows/2004/02/mit/task'
    $safeExe = [System.Security.SecurityElement]::Escape($Exe)
    $safeUser = [System.Security.SecurityElement]::Escape($User)
    $safeWorkingDirectory = [System.Security.SecurityElement]::Escape((Split-Path -Parent $Exe))
    $trigger = if ($Name -eq $startupName) {
        "<LogonTrigger><Enabled>true</Enabled><UserId>$safeUser</UserId></LogonTrigger>"
    } else {
        $start = (Get-Date).AddMinutes(15).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
        "<TimeTrigger id=`"OpenBotRecovery`"><Repetition><Interval>PT24H</Interval><Duration>P3650D</Duration><StopAtDurationEnd>false</StopAtDurationEnd></Repetition><StartBoundary>$start</StartBoundary><Enabled>true</Enabled></TimeTrigger>"
    }
    $argument = if ($Name -eq $startupName) { '--monitor' } else { '--wake' }
    $safeArgument = [System.Security.SecurityElement]::Escape($argument)
    $wakeToRun = if ($Name -eq $wakeName) { 'true' } else { 'false' }
    @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="$ns">
  <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
  <Triggers>$trigger</Triggers>
  <Principals><Principal id="Author"><UserId>$safeUser</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable><Enabled>true</Enabled><Hidden>false</Hidden><RunOnlyIfIdle>false</RunOnlyIfIdle><WakeToRun>$wakeToRun</WakeToRun><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>7</Priority><RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure></Settings>
  <Actions Context="Author"><Exec><Command>$safeExe</Command><Arguments>$safeArgument</Arguments><WorkingDirectory>$safeWorkingDirectory</WorkingDirectory></Exec></Actions>
</Task>
"@
}

if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) { throw "Build executable not found: $Executable. Build the Release configuration first." }
$resolvedExe = (Resolve-Path -LiteralPath $Executable).Path
if ($resolvedExe -match '[\\/]publish[\\/]') { throw 'Refusing to use publish\\; use the current Release build under src\\OrcaPowerManager\\bin.' }
$currentUser = "$env:USERDOMAIN\$env:USERNAME"
if ([string]::IsNullOrWhiteSpace($env:USERNAME)) { throw 'Interactive user could not be determined.' }

New-Item -ItemType Directory -Force -Path $BackupDirectory | Out-Null
$manifestPath = Join-Path $BackupDirectory 'manifest.json'
if (Test-Path -LiteralPath $manifestPath) {
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    if ($manifest.version -ne 1 -or $null -eq $manifest.tasks) { throw 'Existing backup manifest is invalid; refusing to overwrite it.' }
    foreach ($name in $taskNames) {
        $entry = $manifest.tasks.$name
        if ($null -eq $entry -or $entry.existed -isnot [bool]) { throw "Backup manifest entry for $name is invalid." }
        if ($entry.existed) {
            $xmlPath = Join-Path $BackupDirectory "$name.xml"
            if (-not (Test-Path -LiteralPath $xmlPath)) { throw "Backup XML for $name is missing; refusing to change any task." }
            try { [xml](Get-Content -Raw -LiteralPath $xmlPath) | Out-Null }
            catch { throw "Backup XML for $name is invalid; refusing to change any task." }
        }
    }
} else {
    if (@(Get-ChildItem -LiteralPath $BackupDirectory -Force).Count -gt 0) {
        throw 'Backup directory contains files but no manifest; refusing to overwrite a partial backup.'
    }
    $snapshot = [ordered]@{ version = 1; tasks = [ordered]@{} }
    foreach ($name in $taskNames) {
        $xml = Get-ExistingTaskXml $name
        $snapshot.tasks[$name] = @{ existed = $null -ne $xml }
        if ($null -ne $xml) {
            Set-Content -Encoding Unicode -LiteralPath (Join-Path $BackupDirectory "$name.xml") -Value $xml
        }
    }
    $tempManifest = "$manifestPath.tmp"
    $snapshot | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 -LiteralPath $tempManifest
    Move-Item -LiteralPath $tempManifest -Destination $manifestPath -Force
    $manifest = $snapshot
}

# Snapshot the current OpenBot task pair for rollback if either registration fails.
$before = @{}
foreach ($name in $taskNames) {
    $before[$name] = Get-ExistingTaskXml $name
    Assert-ManagerTask $name $before[$name]
}
try {
    foreach ($name in $taskNames) {
        Register-TaskXml $name (Get-TaskDefinition $name $resolvedExe $currentUser)
    }
} catch {
    $installError = $_
    foreach ($name in $taskNames) {
        try {
            if ($null -eq $before[$name]) { Remove-Task $name }
            else { Register-TaskXml $name $before[$name] }
        } catch { Write-Warning "Rollback of $name failed: $($_.Exception.GetType().Name)" }
    }
    throw $installError
}

Write-Output "Installed $startupName and $wakeName from $resolvedExe. Backups: $BackupDirectory"
