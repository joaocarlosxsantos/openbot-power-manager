[CmdletBinding()]
param([string]$Executable = (Join-Path $PSScriptRoot '..\publish\OrcaPowerManager.exe'))

$ErrorActionPreference = 'Stop'
$taskNames = @('OrcaPowerManagerStartup', 'OrcaPowerManagerWake')
$backup = Join-Path $env:LOCALAPPDATA 'OrcaPowerManager\task-backup'
if (-not (Test-Path -LiteralPath $Executable)) { throw "Executable not found: $Executable" }
New-Item -ItemType Directory -Force -Path $backup | Out-Null

# Preserve both current task definitions before registering either replacement.
$manifest = @{}
foreach ($name in $taskNames) {
    $task = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
    $manifest[$name] = $null -ne $task
    if ($task) {
        Export-ScheduledTask -TaskName $name | Set-Content -Encoding Unicode -LiteralPath (Join-Path $backup "$name.xml")
    }
}
$manifest | ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $backup 'manifest.json')

$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -RestartCount 3 `
    -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -WakeToRun
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
$startup = New-ScheduledTaskAction -Execute $Executable -Argument '--monitor'
$wake = New-ScheduledTaskAction -Execute $Executable -Argument '--wake'
$logon = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$initialWake = New-ScheduledTaskTrigger -Daily -At (Get-Date).AddMinutes(15)

Register-ScheduledTask -TaskName 'OrcaPowerManagerStartup' -Action $startup -Trigger $logon `
    -Settings $settings -Principal $principal -Description 'OpenBot power manager v1' -Force | Out-Null
Register-ScheduledTask -TaskName 'OrcaPowerManagerWake' -Action $wake -Trigger $initialWake `
    -Settings $settings -Principal $principal -Description 'OpenBot power manager v1' -Force | Out-Null
# WakeTasks identifies the recurring fallback by this stable trigger id before it replaces due triggers.
$xml = [xml](Export-ScheduledTask -TaskName 'OrcaPowerManagerWake')
$ns = [System.Xml.XmlNamespaceManager]::new($xml.NameTable)
$ns.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
$recovery = $xml.SelectSingleNode('//t:Triggers/t:CalendarTrigger', $ns)
if (-not $recovery) { throw 'Could not create the recurring recovery trigger.' }
$recovery.SetAttribute('id', 'OpenBotRecovery')
Register-ScheduledTask -TaskName 'OrcaPowerManagerWake' -Xml $xml.OuterXml -Force | Out-Null
Write-Output "Tasks registered. Previous definitions (if any) are in $backup"
