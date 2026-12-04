[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$scriptRoot = Split-Path -Parent $PSScriptRoot
$installer = Join-Path $scriptRoot 'Install-OpenBotPowerManager.ps1'
$uninstaller = Join-Path $scriptRoot 'Uninstall-OpenBotPowerManager.ps1'
$sandbox = Join-Path ([IO.Path]::GetTempPath()) "openbot-task-script-tests-$([guid]::NewGuid().ToString('N'))"
$oldLocalAppData = $env:LOCALAPPDATA
$global:TestTaskStore = @{}
$global:TestFailRegisterName = $null
$global:TestTaskCalls = 0

function global:TestGet-ScheduledTask {
    param([string]$TaskName, [string]$ErrorAction)
    $global:TestTaskCalls = $global:TestTaskCalls + 1
    if ($global:TestTaskStore.ContainsKey($TaskName)) { return [pscustomobject]@{ TaskName = $TaskName } }
    return $null
}
function global:TestExport-ScheduledTask {
    param([string]$TaskName)
    $global:TestTaskCalls = $global:TestTaskCalls + 1
    return $global:TestTaskStore[$TaskName].Xml
}
function global:TestRegister-ScheduledTask {
    param([string]$TaskName, [string]$Xml, [bool]$Force)
    $global:TestTaskCalls = $global:TestTaskCalls + 1
    if ($global:TestFailRegisterName -eq $TaskName) {
        $global:TestFailRegisterName = $null
        throw "Injected isolated failure for $TaskName"
    }
    [xml]$Xml | Out-Null
    $global:TestTaskStore[$TaskName] = [pscustomobject]@{ TaskName = $TaskName; Xml = $Xml }
}
function global:TestUnregister-ScheduledTask {
    param([string]$TaskName, [bool]$Confirm, [string]$ErrorAction)
    $global:TestTaskCalls = $global:TestTaskCalls + 1
    $global:TestTaskStore.Remove($TaskName) | Out-Null
}

function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "Assertion failed: $Message" }
}
function New-OriginalXml([string]$Description) {
    return "<Task><RegistrationInfo><Description>OpenBot power manager v1</Description><Source>$Description</Source></RegistrationInfo></Task>"
}
function New-ForeignXml([string]$Description) {
    return "<Task><RegistrationInfo><Description>$Description</Description></RegistrationInfo></Task>"
}
function Reset-Sandbox {
    if (Test-Path -LiteralPath $sandbox) { Remove-Item -LiteralPath $sandbox -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $sandbox | Out-Null
    $env:LOCALAPPDATA = $sandbox
    $global:TestTaskStore = @{}
    $global:TestFailRegisterName = $null
    $global:TestTaskCalls = 0
    $exe = Join-Path $sandbox 'OrcaPowerManager.exe'
    Set-Content -LiteralPath $exe -Value 'isolated placeholder'
    return $exe
}
function Invoke-Install([string]$Exe) {
    & $installer -Executable $Exe -BackupDirectory (Join-Path $sandbox 'backup') -TaskCmdletPrefix 'Test'
}
function Invoke-InstallDefault {
    & $installer -BackupDirectory (Join-Path $sandbox 'backup') -TaskCmdletPrefix 'Test'
}
function Invoke-Uninstall {
    & $uninstaller -BackupDirectory (Join-Path $sandbox 'backup') -TaskCmdletPrefix 'Test'
}

try {
    # Legacy Orca tasks stay byte-for-byte untouched while the new names install.
    $exe = Reset-Sandbox
    $global:TestTaskStore['OrcaPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerStartup'; Xml = (New-OriginalXml 'legacy startup') }
    $global:TestTaskStore['OrcaPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerWake'; Xml = (New-OriginalXml 'legacy wake') }
    $originalLegacy = @($global:TestTaskStore['OrcaPowerManagerStartup'].Xml, $global:TestTaskStore['OrcaPowerManagerWake'].Xml)
    $originalOpenBot = @{
        OpenBotPowerManagerStartup = New-OriginalXml 'old startup'
        OpenBotPowerManagerWake = New-ForeignXml 'pre-existing unrelated task'
    }
    foreach ($name in $originalOpenBot.Keys) { $global:TestTaskStore[$name] = [pscustomobject]@{ TaskName = $name; Xml = $originalOpenBot[$name] } }
    Invoke-Install $exe | Out-Null
    $backupPath = Join-Path $sandbox 'backup'
    $savedStartup = Get-Content -Raw (Join-Path $backupPath 'OpenBotPowerManagerStartup.xml')
    Invoke-Install $exe | Out-Null
    Assert ($savedStartup -ceq (Get-Content -Raw (Join-Path $backupPath 'OpenBotPowerManagerStartup.xml'))) 'reinstall overwrote the original backup'
    Assert ($global:TestTaskStore['OrcaPowerManagerStartup'].Xml -ceq $originalLegacy[0]) 'installer changed Orca startup task'
    Assert ($global:TestTaskStore['OrcaPowerManagerWake'].Xml -ceq $originalLegacy[1]) 'installer changed Orca wake task'
    $wakeXml = [xml]$global:TestTaskStore['OpenBotPowerManagerWake'].Xml
    $ns = [System.Xml.XmlNamespaceManager]::new($wakeXml.NameTable)
    $ns.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
    Assert ($null -ne $wakeXml.SelectSingleNode('//t:TimeTrigger[@id="OpenBotRecovery"]', $ns)) 'recovery trigger is not a TimeTrigger'
    Assert ($wakeXml.SelectSingleNode('//t:TimeTrigger[@id="OpenBotRecovery"]/t:Repetition/t:Interval', $ns).InnerText -eq 'PT24H') 'recovery must not wake the PC every few minutes'
    Assert ($null -eq $wakeXml.SelectSingleNode('//t:CalendarTrigger', $ns)) 'installer created an incompatible CalendarTrigger'
    Assert ($wakeXml.SelectSingleNode('//t:Actions/t:Exec/t:Arguments', $ns).InnerText -eq '--wake') 'wake action argument is wrong'
    Invoke-Uninstall | Out-Null
    foreach ($name in $originalOpenBot.Keys) { Assert ($global:TestTaskStore[$name].Xml.Trim() -ceq $originalOpenBot[$name].Trim()) "uninstall did not restore $name" }
    Invoke-Uninstall | Out-Null
    Write-Output 'PASS: legacy-task isolation, TimeTrigger compatibility, backup idempotence, and repeated restore'

    # First install without prior OpenBot tasks, then uninstall twice: absent originals remain absent.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'uninstall kept a new startup task'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall kept a new wake task'
    Invoke-Uninstall | Out-Null
    Write-Output 'PASS: clean install and idempotent removal with no previous tasks'

    # Default install target is the current Release build, never the stale publish directory.
    $exe = Reset-Sandbox
    Invoke-InstallDefault | Out-Null
    $expectedBuild = (Resolve-Path (Join-Path $scriptRoot '..\src\OrcaPowerManager\bin\Release\net8.0-windows\OrcaPowerManager.exe')).Path
    $installed = [xml]$global:TestTaskStore['OpenBotPowerManagerStartup'].Xml
    $ns = [System.Xml.XmlNamespaceManager]::new($installed.NameTable)
    $ns.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
    Assert ($installed.SelectSingleNode('//t:Actions/t:Exec/t:Command', $ns).InnerText -eq $expectedBuild) 'default executable must be the current Release build'
    Invoke-Uninstall | Out-Null
    $publishExe = Join-Path $sandbox 'publish\OrcaPowerManager.exe'
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $publishExe) | Out-Null
    Set-Content -LiteralPath $publishExe -Value 'stale publish placeholder'
    $callsBeforePublishReject = $global:TestTaskCalls
    try { & $installer -Executable $publishExe -BackupDirectory (Join-Path $sandbox 'publish-backup') -TaskCmdletPrefix 'Test' | Out-Null; throw 'publish executable should be rejected' }
    catch { if ($_.Exception.Message -notmatch 'Refusing to use publish') { throw } }
    Assert ($global:TestTaskCalls -eq $callsBeforePublishReject) 'publish rejection must happen before touching task command shims'
    Write-Output 'PASS: default executable uses Release build; publish path is refused before task access'

    # Missing backup is rejected before any registration or removal.
    $exe = Reset-Sandbox
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = (New-OriginalXml 'preserve startup') }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = (New-OriginalXml 'preserve wake') }
    Invoke-Install $exe | Out-Null
    $manifestPath = Join-Path $sandbox 'backup\manifest.json'
    $manifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
    Remove-Item -LiteralPath (Join-Path $sandbox 'backup\OpenBotPowerManagerWake.xml')
    $startupBefore = $global:TestTaskStore['OpenBotPowerManagerStartup'].Xml
    $wakeBefore = $global:TestTaskStore['OpenBotPowerManagerWake'].Xml
    try { Invoke-Uninstall | Out-Null; throw 'uninstall should reject missing backup XML' } catch { if ($_.Exception.Message -notmatch 'Backup XML missing') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerStartup'].Xml -ceq $startupBefore) 'startup task changed during missing-backup rejection'
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -ceq $wakeBefore) 'wake task changed during missing-backup rejection'
    Write-Output 'PASS: missing backup rejected before task mutation'

    # Inject a mid-install failure into fake Register-ScheduledTask and verify rollback.
    $exe = Reset-Sandbox
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = (New-OriginalXml 'rollback startup') }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = (New-OriginalXml 'rollback wake') }
    $global:TestFailRegisterName = 'OpenBotPowerManagerWake'
    try { Invoke-Install $exe | Out-Null; throw 'install should fail at injected task registration' } catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerStartup'].Xml -eq (New-OriginalXml 'rollback startup')) 'startup not rolled back'
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -eq (New-OriginalXml 'rollback wake')) 'wake task not rolled back'
    Write-Output 'PASS: failed second registration rolled back the first task'
} finally {
    $env:LOCALAPPDATA = $oldLocalAppData
    if (Test-Path -LiteralPath $sandbox) { Remove-Item -LiteralPath $sandbox -Recurse -Force }
    Remove-Item Function:\TestGet-ScheduledTask, Function:\TestExport-ScheduledTask, Function:\TestRegister-ScheduledTask, Function:\TestUnregister-ScheduledTask -ErrorAction SilentlyContinue
    Remove-Variable TestTaskStore, TestFailRegisterName, TestTaskCalls -Scope Global -ErrorAction SilentlyContinue
}
