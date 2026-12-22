[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName Microsoft.PowerShell.Commands.Management
$scriptRoot = Split-Path -Parent $PSScriptRoot
$installer = Join-Path $scriptRoot 'Install-OpenBotPowerManager.ps1'
$uninstaller = Join-Path $scriptRoot 'Uninstall-OpenBotPowerManager.ps1'
$sandbox = Join-Path ([IO.Path]::GetTempPath()) "openbot-task-script-tests-$([guid]::NewGuid().ToString('N'))"
$oldLocalAppData = $env:LOCALAPPDATA
$oldTestProvider = $env:ORCAPOWERMANAGER_TEST_PROVIDER
$env:ORCAPOWERMANAGER_TEST_PROVIDER = '1'
$global:TestTaskStore = @{}
$global:TestFailRegisterName = $null
$global:TestFailStartName = $null
$global:TestTaskCalls = 0
$global:TestFailGetTask = $false
$global:TestGetTaskErrorOverride = $null
$global:TestNotFoundAsError = $true
$global:TestEmitRegisterError = $false
$global:TestFailUnregisterName = $null
$global:TestStartCalls = 0
$global:TestRegisterCalls = 0
$global:TestUnregisterCalls = 0
$global:TestNormalizeOnRegister = $false

function global:TestGet-ScheduledTask {
    [CmdletBinding()] param([string]$TaskName)
    $global:TestTaskCalls = $global:TestTaskCalls + 1
    if ($null -ne $global:TestGetTaskErrorOverride) { $PSCmdlet.WriteError((& $global:TestGetTaskErrorOverride $TaskName)); return }
    if ($global:TestFailGetTask) { $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new([Exception]::new('synthetic query access denied'), 'SyntheticQueryFailure', [System.Management.Automation.ErrorCategory]::PermissionDenied, $TaskName)); return }
    if ($global:TestTaskStore.ContainsKey($TaskName)) { return [pscustomobject]@{ TaskName = $TaskName } }
    if ($global:TestNotFoundAsError) {
        $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
            [Microsoft.PowerShell.Cmdletization.Cim.CimJobException]::new("Nenhum objeto MSFT_ScheduledTask encontrado para a propriedade 'TaskName' igual a '$TaskName'. Verifique o valor da propriedade e tente novamente."),
            'CmdletizationQuery_NotFound_TaskName',
            [System.Management.Automation.ErrorCategory]::ObjectNotFound,
            $TaskName))
        return
    }
    return $null
}
function global:TestExport-ScheduledTask {
    [CmdletBinding()] param([string]$TaskName)
    $global:TestTaskCalls = $global:TestTaskCalls + 1
    return $global:TestTaskStore[$TaskName].Xml
}
function global:TestRegister-ScheduledTask {
    [CmdletBinding()] param([string]$TaskName, [string]$Xml, [bool]$Force)
    $global:TestTaskCalls = $global:TestTaskCalls + 1
    $global:TestRegisterCalls = $global:TestRegisterCalls + 1
    if ($global:TestEmitRegisterError) { $global:TestEmitRegisterError = $false; $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new([Exception]::new('synthetic non-terminating registration failure'), 'SyntheticRegisterFailure', [System.Management.Automation.ErrorCategory]::InvalidOperation, $TaskName)); return }
    if ($global:TestFailRegisterName -eq $TaskName) {
        $global:TestFailRegisterName = $null
        throw "Injected isolated failure for $TaskName"
    }
    [xml]$Xml | Out-Null
    $storedXml = if ($global:TestNormalizeOnRegister) { ConvertTo-RealisticScheduledTaskXml $TaskName $Xml } else { $Xml }
    $global:TestTaskStore[$TaskName] = [pscustomobject]@{ TaskName = $TaskName; Xml = $storedXml }
}
function global:TestStart-ScheduledTask { [CmdletBinding()] param([string]$TaskName) $global:TestTaskCalls++; if (-not $global:TestTaskStore.ContainsKey($TaskName)) { throw "Cannot start absent synthetic task $TaskName" }; if ($global:TestFailStartName -eq $TaskName) { $global:TestFailStartName = $null; throw "Injected isolated failure for $TaskName" }; $global:TestStartCalls++ }
function global:TestUnregister-ScheduledTask {
    [CmdletBinding(SupportsShouldProcess=$true)] param([string]$TaskName)
    $global:TestTaskCalls = $global:TestTaskCalls + 1
    $global:TestUnregisterCalls = $global:TestUnregisterCalls + 1
    if ($global:TestFailUnregisterName -eq $TaskName) { $global:TestFailUnregisterName = $null; $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new([Exception]::new('synthetic unregister failure'), 'SyntheticUnregisterFailure', [System.Management.Automation.ErrorCategory]::PermissionDenied, $TaskName)); return }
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
function ConvertTo-RealisticScheduledTaskXml([string]$TaskName, [string]$SourceXml) {
    [xml]$doc = $SourceXml
    $ns = 'http://schemas.microsoft.com/windows/2004/02/mit/task'
    $desc = $doc.SelectSingleNode("/*[local-name()='Task']/*[local-name()='RegistrationInfo']/*[local-name()='Description']").InnerText
    $principalUser = $doc.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Principals']/*[local-name()='Principal']/*[local-name()='UserId']").InnerText
    $principalTrimmed = if ([string]::IsNullOrWhiteSpace($principalUser)) { '' } else { $principalUser.Trim() }
    $principalSid = if ($principalTrimmed -match '^S-1-\d+(-\d+)+$') {
        $principalTrimmed
    } else {
        try { ([System.Security.Principal.NTAccount]$principalTrimmed).Translate([System.Security.Principal.SecurityIdentifier]).Value } catch { $principalTrimmed }
    }
    $logonType = $doc.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Principals']/*[local-name()='Principal']/*[local-name()='LogonType']").InnerText
    $settings = $doc.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Settings']")
    $wakeToRun = $settings.SelectSingleNode("*[local-name()='WakeToRun']").InnerText
    $wakeXml = if ($wakeToRun -ceq 'true') { "`r`n    <WakeToRun>true</WakeToRun>" } else { '' }
    $exec = $doc.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Actions']/*[local-name()='Exec']")
    $cmd = [System.Security.SecurityElement]::Escape($exec.SelectSingleNode("*[local-name()='Command']").InnerText)
    $args = [System.Security.SecurityElement]::Escape($exec.SelectSingleNode("*[local-name()='Arguments']").InnerText)
    $wd = [System.Security.SecurityElement]::Escape($exec.SelectSingleNode("*[local-name()='WorkingDirectory']").InnerText)
    $triggerNode = $doc.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Triggers']").FirstChild
    $triggerXml = if ($triggerNode.LocalName -eq 'LogonTrigger') {
        $tUser = [System.Security.SecurityElement]::Escape($triggerNode.SelectSingleNode("*[local-name()='UserId']").InnerText)
        "<LogonTrigger>`r`n      <UserId>$tUser</UserId>`r`n    </LogonTrigger>"
    } else {
        $tid = [System.Security.SecurityElement]::Escape($triggerNode.GetAttribute('id'))
        $startRaw = $triggerNode.SelectSingleNode("*[local-name()='StartBoundary']").InnerText
        $startLocal = [DateTimeOffset]::Parse($startRaw, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind).ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:sszzz", [System.Globalization.CultureInfo]::InvariantCulture)
        $start = [System.Security.SecurityElement]::Escape($startLocal)
        $intervalRaw = $triggerNode.SelectSingleNode("*[local-name()='Repetition']/*[local-name()='Interval']").InnerText
        $durationRaw = $triggerNode.SelectSingleNode("*[local-name()='Repetition']/*[local-name()='Duration']").InnerText
        $interval = [System.Security.SecurityElement]::Escape([System.Xml.XmlConvert]::ToString([System.Xml.XmlConvert]::ToTimeSpan($intervalRaw)))
        $duration = [System.Security.SecurityElement]::Escape([System.Xml.XmlConvert]::ToString([System.Xml.XmlConvert]::ToTimeSpan($durationRaw)))
        $enabledNode = $triggerNode.SelectSingleNode("*[local-name()='Enabled']")
        $enabledXml = if ($null -ne $enabledNode -and $enabledNode.InnerText.Trim() -ceq 'false') { "`r`n      <Enabled>false</Enabled>" } else { '' }
        "<TimeTrigger id=`"$tid`">`r`n      <StartBoundary>$start</StartBoundary>$enabledXml`r`n      <Repetition>`r`n        <Interval>$interval</Interval>`r`n        <Duration>$duration</Duration>`r`n      </Repetition>`r`n    </TimeTrigger>"
    }
    return @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="$ns">
  <RegistrationInfo>
    <Description>$([System.Security.SecurityElement]::Escape($desc))</Description>
    <URI>\$TaskName</URI>
    <SecurityDescriptor />
  </RegistrationInfo>
  <Principals>
    <Principal id="Author">
      <UserId>$([System.Security.SecurityElement]::Escape($principalSid))</UserId>
      <LogonType>$([System.Security.SecurityElement]::Escape($logonType))</LogonType>
    </Principal>
  </Principals>
  <Settings>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <RestartOnFailure>
      <Count>3</Count>
      <Interval>PT1M</Interval>
    </RestartOnFailure>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <DisallowStartOnRemoteAppSession>false</DisallowStartOnRemoteAppSession>$wakeXml
    <IdleSettings>
      <Duration>PT10M</Duration>
      <WaitTimeout>PT1H</WaitTimeout>
      <StopOnIdleEnd>true</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <UseUnifiedSchedulingEngine>true</UseUnifiedSchedulingEngine>
  </Settings>
  <Triggers>
    $triggerXml
  </Triggers>
  <Actions Context="Author">
    <Exec>
      <Command>$cmd</Command>
      <Arguments>$args</Arguments>
      <WorkingDirectory>$wd</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
"@
}
function Reset-Sandbox {
    if (Test-Path -LiteralPath $sandbox) { Remove-Item -LiteralPath $sandbox -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $sandbox | Out-Null
    $env:LOCALAPPDATA = $sandbox
    $global:TestTaskStore = @{}
    $global:TestFailRegisterName = $null
    $global:TestFailStartName = $null
    $global:TestTaskCalls = 0
    $global:TestFailGetTask = $false
    $global:TestGetTaskErrorOverride = $null
    $global:TestNotFoundAsError = $true
    $global:TestEmitRegisterError = $false
    $global:TestFailUnregisterName = $null
    $global:TestStartCalls = 0
    $global:TestRegisterCalls = 0
    $global:TestUnregisterCalls = 0
    $global:TestNormalizeOnRegister = $false
    $global:TestStartedCommand = @()
    $exe = Join-Path $sandbox 'OrcaPowerManager.exe'
    Set-Content -LiteralPath $exe -Value 'isolated placeholder'
    $modulePath = Join-Path $sandbox 'IsolatedTaskProvider.psm1'
    @'
function Get-ScheduledTask { [CmdletBinding()] param($TaskName); global:TestGet-ScheduledTask @PSBoundParameters }
function Export-ScheduledTask { [CmdletBinding()] param($TaskName); global:TestExport-ScheduledTask @PSBoundParameters }
function Register-ScheduledTask { [CmdletBinding()] param($TaskName, $Xml, [switch]$Force); global:TestRegister-ScheduledTask @PSBoundParameters }
function Unregister-ScheduledTask { [CmdletBinding(SupportsShouldProcess=$true)] param($TaskName); global:TestUnregister-ScheduledTask @PSBoundParameters }
function Start-ScheduledTask { [CmdletBinding()] param($TaskName); global:TestStart-ScheduledTask @PSBoundParameters }
Export-ModuleMember -Function Get-ScheduledTask, Export-ScheduledTask, Register-ScheduledTask, Unregister-ScheduledTask, Start-ScheduledTask
'@ | Set-Content -LiteralPath $modulePath
    return $exe
}
function Invoke-Install([string]$Exe) {
    & $installer -Executable $Exe -BackupDirectory (Join-Path $sandbox 'backup') -TaskModulePath (Join-Path $sandbox 'IsolatedTaskProvider.psm1')
}
function Invoke-InstallDefault {
    & $installer -BackupDirectory (Join-Path $sandbox 'backup') -TaskModulePath (Join-Path $sandbox 'IsolatedTaskProvider.psm1')
}
function Invoke-Uninstall([string]$RequestName, [string]$AcknowledgedName, [string]$ResumeName,
    [string]$ResumedName, [string]$CompleteName, [string]$ShutdownCompleteName, [int]$TimeoutSeconds = 10) {
    $suffix = [guid]::NewGuid().ToString('N')
    if (-not $RequestName) { $RequestName = "Local\OpenBotPowerTests_${suffix}_Stop" }
    if (-not $AcknowledgedName) { $AcknowledgedName = "Local\OpenBotPowerTests_${suffix}_Ack" }
    if (-not $ResumeName) { $ResumeName = "Local\OpenBotPowerTests_${suffix}_Resume" }
    if (-not $ResumedName) { $ResumedName = "Local\OpenBotPowerTests_${suffix}_Resumed" }
    if (-not $CompleteName) { $CompleteName = "Local\OpenBotPowerTests_${suffix}_Complete" }
    if (-not $ShutdownCompleteName) { $ShutdownCompleteName = "Local\OpenBotPowerTests_${suffix}_Shutdown" }
    $names = @($RequestName,$AcknowledgedName,$ResumeName,$ResumedName,$CompleteName,$ShutdownCompleteName)
    if ($names -contains 'Local\OrcaPowerManagerOpenBotStop' -or $names -contains 'Local\OrcaPowerManagerOpenBotStopped' -or
        $names | Where-Object { $_ -like 'Global\*' }) { throw 'Test attempted to use a production or Global event name.' }
    $arguments = @{ BackupDirectory = (Join-Path $sandbox 'backup'); TaskModulePath = (Join-Path $sandbox 'IsolatedTaskProvider.psm1');
        MonitorStopEventName = $RequestName; MonitorStopAcknowledgedEventName = $AcknowledgedName;
        MonitorResumeEventName = $ResumeName; MonitorResumedEventName = $ResumedName;
        MonitorCompleteEventName = $CompleteName; MonitorShutdownCompleteEventName = $ShutdownCompleteName;
        MonitorStopTimeoutSeconds = $TimeoutSeconds;
        TestMonitorRestartAction = { param($FilePath, $ArgumentList, $WorkingDirectory)
            $global:TestStartCalls = $global:TestStartCalls + 1
            $global:TestStartedCommand = @($FilePath, $ArgumentList, $WorkingDirectory)
        }.GetNewClosure() }
    & $uninstaller @arguments
}

try {
    # Foreign OpenBot-name collisions fail before backup or task mutation; Orca tasks remain byte-for-byte intact.
    $exe = Reset-Sandbox
    $global:TestTaskStore['OrcaPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerStartup'; Xml = (New-OriginalXml 'legacy startup') }
    $global:TestTaskStore['OrcaPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerWake'; Xml = (New-OriginalXml 'legacy wake') }
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = (New-OriginalXml 'foreign startup') }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = (New-ForeignXml 'foreign wake') }
    $original = @{}; foreach ($name in $global:TestTaskStore.Keys) { $original[$name] = $global:TestTaskStore[$name].Xml }
    try { Invoke-Install $exe | Out-Null; throw 'install should reject foreign-name collisions' }
    catch { if ($_.Exception.Message -notmatch 'Refusing first install over an existing OpenBot task') { throw } }
    Assert ($global:TestRegisterCalls -eq 0 -and $global:TestUnregisterCalls -eq 0) 'collision attempt registered or removed a task'
    foreach ($name in $original.Keys) { Assert ($global:TestTaskStore[$name].Xml -ceq $original[$name]) "collision changed $name" }
    Assert (-not (Test-Path (Join-Path $sandbox 'backup\manifest.json'))) 'collision wrote a backup manifest before rejecting the task'
    Write-Output 'PASS: foreign OpenBot task collisions fail closed and Orca tasks remain untouched'

    # Clean install/reinstall verifies current ownership metadata, XML triggers and persistent backup behavior.
    $exe = Reset-Sandbox
    $global:TestTaskStore['OrcaPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerStartup'; Xml = (New-OriginalXml 'legacy startup') }
    $global:TestTaskStore['OrcaPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerWake'; Xml = (New-OriginalXml 'legacy wake') }
    $legacy = @($global:TestTaskStore['OrcaPowerManagerStartup'].Xml, $global:TestTaskStore['OrcaPowerManagerWake'].Xml)
    Invoke-Install $exe | Out-Null
    $backupPath = Join-Path $sandbox 'backup'
    $manifestBeforeReinstall = Get-Content -Raw (Join-Path $backupPath 'manifest.json') | ConvertFrom-Json
    Invoke-Install $exe | Out-Null
    $manifestAfterReinstall = Get-Content -Raw (Join-Path $backupPath 'manifest.json') | ConvertFrom-Json
    foreach ($name in @('OpenBotPowerManagerStartup','OpenBotPowerManagerWake')) {
        Assert ($manifestBeforeReinstall.tasks.$name.existed -eq $manifestAfterReinstall.tasks.$name.existed) 'reinstall changed the original backup-presence record'
        Assert (-not [string]::IsNullOrWhiteSpace($manifestAfterReinstall.tasks.$name.installedXml)) 'reinstall lost the verified installed XML record'
    }
    Assert ($global:TestTaskStore['OrcaPowerManagerStartup'].Xml -ceq $legacy[0]) 'installer changed Orca startup task'
    Assert ($global:TestTaskStore['OrcaPowerManagerWake'].Xml -ceq $legacy[1]) 'installer changed Orca wake task'
    [xml]$wakeXml = $global:TestTaskStore['OpenBotPowerManagerWake'].Xml
    $ns = [System.Xml.XmlNamespaceManager]::new($wakeXml.NameTable)
    $ns.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
    Assert ($null -ne $wakeXml.SelectSingleNode('//t:TimeTrigger[@id="OpenBotRecovery"]', $ns)) 'recovery trigger is not a TimeTrigger'
    Assert ($wakeXml.SelectSingleNode('//t:TimeTrigger[@id="OpenBotRecovery"]/t:Repetition/t:Interval', $ns).InnerText -eq 'PT24H') 'recovery must not wake the PC every few minutes'
    Assert ($null -eq $wakeXml.SelectSingleNode('//t:CalendarTrigger', $ns)) 'installer created an incompatible CalendarTrigger'
    Assert ($wakeXml.SelectSingleNode('//t:Actions/t:Exec/t:Arguments', $ns).InnerText -eq '--wake') 'wake action argument is wrong'
    Invoke-Uninstall | Out-Null
    Assert ($global:TestTaskStore['OrcaPowerManagerStartup'].Xml -ceq $legacy[0]) 'uninstall changed Orca startup task'
    Assert ($global:TestTaskStore['OrcaPowerManagerWake'].Xml -ceq $legacy[1]) 'uninstall changed Orca wake task'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'reused restored backup resurrected startup'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'reused restored backup resurrected wake'
    Invoke-Install $exe | Out-Null
    Assert (@(Get-ChildItem -LiteralPath $backupPath -Filter 'history-*').Count -ge 1) 'reinstall after uninstall did not archive restored manifest'
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'reinstall reused stale startup backup'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'reinstall reused stale wake backup'
    Write-Output 'PASS: Orca task isolation, TimeTrigger compatibility, backup idempotence, restored manifest archive'

    # Clean install and idempotent uninstall with no previous tasks.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    Invoke-Uninstall | Out-Null
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'uninstall kept a new startup task'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall kept a new wake task'
    Write-Output 'PASS: clean install and idempotent removal with no previous tasks'

    # Uninstall signals only synthetic monitor-stop events before task removal.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $suffix = [guid]::NewGuid().ToString('N')
    $req = "Local\OpenBotPowerTests_${suffix}_Stop"
    $ack = "Local\OpenBotPowerTests_${suffix}_Ack"
    $res = "Local\OpenBotPowerTests_${suffix}_Resume"
    $resd = "Local\OpenBotPowerTests_${suffix}_Resumed"
    $cmp = "Local\OpenBotPowerTests_${suffix}_Complete"
    $sd = "Local\OpenBotPowerTests_${suffix}_Shutdown"
    $reqEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $req)
    $ackEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $ack)
    $resEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $res)
    $resdEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $resd)
    $cmpEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $cmp)
    $sdEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $sd)
    try {
        $worker = Start-Job -ScriptBlock {
            param($r, $a, $c, $s)
            $re = [System.Threading.EventWaitHandle]::OpenExisting($r)
            $ae = [System.Threading.EventWaitHandle]::OpenExisting($a)
            $ce = [System.Threading.EventWaitHandle]::OpenExisting($c)
            $se = [System.Threading.EventWaitHandle]::OpenExisting($s)
            if ($re.WaitOne(5000)) { [void]$ae.Set(); if ($ce.WaitOne(5000)) { [void]$se.Set() } }
            $re.Dispose(); $ae.Dispose(); $ce.Dispose(); $se.Dispose()
        } -ArgumentList $req, $ack, $cmp, $sd
        Invoke-Uninstall -RequestName $req -AcknowledgedName $ack -ResumeName $res -ResumedName $resd -CompleteName $cmp -ShutdownCompleteName $sd | Out-Null
        Wait-Job $worker | Out-Null
        Assert ($worker.State -eq 'Completed') 'synthetic monitor stop worker did not finish'
        Remove-Job $worker
    } finally {
        $reqEv.Dispose(); $ackEv.Dispose(); $resEv.Dispose(); $resdEv.Dispose(); $cmpEv.Dispose(); $sdEv.Dispose()
    }
    Write-Output 'PASS: uninstall signals only synthetic monitor-stop events before task restore'

    # Missing synthetic monitor acknowledgement blocks uninstall before task mutation.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $suffix = [guid]::NewGuid().ToString('N')
    $req = "Local\OpenBotPowerTests_${suffix}_Stop"
    $ack = "Local\OpenBotPowerTests_${suffix}_Ack"
    $res = "Local\OpenBotPowerTests_${suffix}_Resume"
    $resd = "Local\OpenBotPowerTests_${suffix}_Resumed"
    $cmp = "Local\OpenBotPowerTests_${suffix}_Complete"
    $sd = "Local\OpenBotPowerTests_${suffix}_Shutdown"
    $requestEvent = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $req)
    $ackEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $ack)
    $resEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $res)
    $resdEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $resd)
    $cmpEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $cmp)
    $sdEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $sd)
    try {
        try {
            Invoke-Uninstall -RequestName $req -AcknowledgedName $ack -ResumeName $res -ResumedName $resd -CompleteName $cmp -ShutdownCompleteName $sd -TimeoutSeconds 1 | Out-Null
            throw 'uninstall should fail when monitor does not acknowledge stop'
        } catch { if ($_.Exception.Message -notmatch 'Monitor did not acknowledge stop') { throw } }
        Assert (-not $requestEvent.WaitOne(0)) 'timed-out monitor stop request remained pending'
        Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'timeout removed startup task before acknowledgement'
        Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'timeout removed wake task before acknowledgement'
    } finally {
        $requestEvent.Dispose(); $ackEv.Dispose(); $resEv.Dispose(); $resdEv.Dispose(); $cmpEv.Dispose(); $sdEv.Dispose()
    }
    Write-Output 'PASS: missing synthetic monitor acknowledgement blocks uninstall before task mutation'

    # Default executable uses Release build; publish path is refused before task access.
    $exe = Reset-Sandbox
    $expectedBuild = (Resolve-Path (Join-Path $scriptRoot '..\src\OrcaPowerManager\bin\Release\net8.0-windows\OrcaPowerManager.exe')).Path
    Invoke-InstallDefault | Out-Null
    [xml]$installed = $global:TestTaskStore['OpenBotPowerManagerStartup'].Xml
    $ns = [System.Xml.XmlNamespaceManager]::new($installed.NameTable)
    $ns.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
    Assert ($installed.SelectSingleNode('//t:Actions/t:Exec/t:Command', $ns).InnerText -eq $expectedBuild) 'default executable must be the current Release build'
    $publishDir = Join-Path $sandbox 'publish'
    $publishExe = Join-Path $publishDir 'OrcaPowerManager.exe'
    New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
    Set-Content -LiteralPath $publishExe -Value 'stale publish placeholder'
    $callsBeforePublishReject = $global:TestTaskCalls
    try { Invoke-Install $publishExe | Out-Null; throw 'publish executable should be rejected' }
    catch { if ($_.Exception.Message -notmatch 'Refusing to use publish') { throw } }
    Assert ($global:TestTaskCalls -eq $callsBeforePublishReject) 'publish rejection must happen before touching task command shims'
    Write-Output 'PASS: default executable uses Release build; publish path is refused before task access'

    # Regression: invoking installer via powershell -File without -Executable resolves Release build in PS 5.1.
    $null = Reset-Sandbox
    $cliStoreDir = Join-Path $sandbox 'cli-task-store'
    $cliBackupDir = Join-Path $sandbox 'cli-backup'
    $cliModulePath = Join-Path $sandbox 'IsolatedCliTaskProvider.psm1'
    New-Item -ItemType Directory -Force -Path $cliStoreDir | Out-Null
    $oldCliStore = $env:ORCAPOWERMANAGER_TEST_CLI_STORE
    $env:ORCAPOWERMANAGER_TEST_CLI_STORE = $cliStoreDir
    try {
        @'
Add-Type -AssemblyName Microsoft.PowerShell.Commands.Management
function Get-ScheduledTask {
    [CmdletBinding()] param([string]$TaskName)
    $path = Join-Path $env:ORCAPOWERMANAGER_TEST_CLI_STORE "$TaskName.xml"
    if (Test-Path -LiteralPath $path) { return [pscustomobject]@{ TaskName = $TaskName } }
    $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
        [Microsoft.PowerShell.Cmdletization.Cim.CimJobException]::new("Nenhum objeto MSFT_ScheduledTask encontrado para a propriedade 'TaskName' igual a '$TaskName'. Verifique o valor da propriedade e tente novamente."),
        'CmdletizationQuery_NotFound_TaskName',
        [System.Management.Automation.ErrorCategory]::ObjectNotFound,
        $TaskName))
}
function Export-ScheduledTask {
    [CmdletBinding()] param([string]$TaskName)
    $path = Join-Path $env:ORCAPOWERMANAGER_TEST_CLI_STORE "$TaskName.xml"
    return Get-Content -Raw -LiteralPath $path
}
function Register-ScheduledTask {
    [CmdletBinding()] param([string]$TaskName, [string]$Xml, [switch]$Force)
    [xml]$Xml | Out-Null
    Set-Content -Encoding Unicode -LiteralPath (Join-Path $env:ORCAPOWERMANAGER_TEST_CLI_STORE "$TaskName.xml") -Value $Xml
}
function Unregister-ScheduledTask {
    [CmdletBinding(SupportsShouldProcess=$true)] param([string]$TaskName)
    $path = Join-Path $env:ORCAPOWERMANAGER_TEST_CLI_STORE "$TaskName.xml"
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
}
function Start-ScheduledTask {
    [CmdletBinding()] param([string]$TaskName)
    $path = Join-Path $env:ORCAPOWERMANAGER_TEST_CLI_STORE "$TaskName.xml"
    if (-not (Test-Path -LiteralPath $path)) { throw "Cannot start absent synthetic task $TaskName" }
    Add-Content -LiteralPath (Join-Path $env:ORCAPOWERMANAGER_TEST_CLI_STORE 'started.log') -Value $TaskName
}
Export-ModuleMember -Function Get-ScheduledTask, Export-ScheduledTask, Register-ScheduledTask, Unregister-ScheduledTask, Start-ScheduledTask
'@ | Set-Content -LiteralPath $cliModulePath
        $oldErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $cliOutput = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -BackupDirectory $cliBackupDir -TaskModulePath $cliModulePath 2>&1
            $cliExitCode = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $oldErrorAction
        }
        Assert ($cliExitCode -eq 0) "powershell -File without -Executable failed (exit $cliExitCode): $($cliOutput -join [Environment]::NewLine)"
        foreach ($name in @('OpenBotPowerManagerStartup', 'OpenBotPowerManagerWake')) {
            $taskXmlPath = Join-Path $cliStoreDir "$name.xml"
            Assert (Test-Path -LiteralPath $taskXmlPath) "powershell -File did not register synthetic task $name"
            [xml]$cliInstalled = Get-Content -Raw -LiteralPath $taskXmlPath
            $cliNs = [System.Xml.XmlNamespaceManager]::new($cliInstalled.NameTable)
            $cliNs.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
            Assert ($cliInstalled.SelectSingleNode('//t:Actions/t:Exec/t:Command', $cliNs).InnerText -eq $expectedBuild) "powershell -File did not resolve Release build for $name"
        }
        $startedTasks = @(Get-Content -LiteralPath (Join-Path $cliStoreDir 'started.log'))
        Assert ($startedTasks -contains 'OpenBotPowerManagerStartup') 'powershell -File did not start synthetic startup task'
        Assert (Test-Path -LiteralPath (Join-Path $cliBackupDir 'manifest.json')) 'powershell -File did not write backup manifest'
    } finally {
        $env:ORCAPOWERMANAGER_TEST_CLI_STORE = $oldCliStore
    }
    Write-Output 'PASS: powershell -File without -Executable resolves Release build using isolated synthetic provider'

    # Missing backup is rejected before any registration or removal.
    $exe = Reset-Sandbox
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = (New-OriginalXml 'preserve startup') }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = (New-OriginalXml 'preserve wake') }
    try { Invoke-Install $exe | Out-Null; throw 'first install should refuse existing OpenBot tasks' } catch { if ($_.Exception.Message -notmatch 'Refusing first install') { throw } }
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $manifestPath = Join-Path $sandbox 'backup\manifest.json'
    $manifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
    $manifest.tasks.OpenBotPowerManagerWake.existed = $true
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    $startupBefore = $global:TestTaskStore['OpenBotPowerManagerStartup'].Xml
    $wakeBefore = $global:TestTaskStore['OpenBotPowerManagerWake'].Xml
    try { Invoke-Uninstall | Out-Null; throw 'uninstall should reject missing backup XML' } catch { if ($_.Exception.Message -notmatch 'Backup XML missing') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerStartup'].Xml -ceq $startupBefore) 'startup task changed during missing-backup rejection'
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -ceq $wakeBefore) 'wake task changed during missing-backup rejection'
    Write-Output 'PASS: missing backup rejected before task mutation'

    # Inject a mid-install failure into fake Register-ScheduledTask and verify rollback.
    $exe = Reset-Sandbox
    $global:TestFailRegisterName = 'OpenBotPowerManagerWake'
    try { Invoke-Install $exe | Out-Null; throw 'install should fail at injected task registration' } catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'startup remained after rollback'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'wake remained after rollback'
    Write-Output 'PASS: failed second registration rolled back first task and left absent task absent'

    # Non-terminating registration error blocks installation success.
    $exe = Reset-Sandbox
    $global:TestEmitRegisterError = $true
    try { Invoke-Install $exe | Out-Null; throw 'install should fail on non-terminating registration error' } catch { if ($_.Exception.Message -notmatch 'synthetic non-terminating registration failure') { throw } }
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'install reported through a non-terminating error without registering the task'
    Write-Output 'PASS: non-terminating registration failure blocks installation success'

    # Non-terminating registration error during uninstall rolls back cleanly.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $global:TestFailUnregisterName = 'OpenBotPowerManagerWake'
    try { Invoke-Uninstall | Out-Null; throw 'uninstall should fail on unregister error' } catch { if ($_.Exception.Message -notmatch 'synthetic unregister failure') { throw } }
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'restore error left startup absent without throwing'
    Write-Output 'PASS: non-terminating registration failure blocks uninstall success'

    # Query failure aborts uninstall before task mutation.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $global:TestFailGetTask = $true
    try { Invoke-Uninstall | Out-Null; throw 'uninstall should fail on query failure' } catch { if ($_.Exception.Message -notmatch 'synthetic query access denied') { throw } }
    $global:TestFailGetTask = $false
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'query failure was treated as an absent task'
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'query failure removed a task'
    Write-Output 'PASS: query failure aborts uninstall before task mutation'

    # Rollback after monitor stop request restarts only the saved synthetic monitor command.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $suffix = [guid]::NewGuid().ToString('N')
    $req = "Local\OpenBotPowerTests_${suffix}_Stop"
    $ack = "Local\OpenBotPowerTests_${suffix}_Ack"
    $res = "Local\OpenBotPowerTests_${suffix}_Resume"
    $resd = "Local\OpenBotPowerTests_${suffix}_Resumed"
    $cmp = "Local\OpenBotPowerTests_${suffix}_Complete"
    $sd = "Local\OpenBotPowerTests_${suffix}_Shutdown"
    $reqEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $req)
    $ackEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $ack)
    $resEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $res)
    $resdEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $resd)
    $cmpEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $cmp)
    $sdEv = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $sd)
    try {
        $ackWorker = Start-Job -ScriptBlock {
            param($r, $a)
            $re = [System.Threading.EventWaitHandle]::OpenExisting($r)
            $ae = [System.Threading.EventWaitHandle]::OpenExisting($a)
            if ($re.WaitOne(5000)) { [void]$ae.Set() }
            $re.Dispose(); $ae.Dispose()
        } -ArgumentList $req, $ack
        $global:TestFailUnregisterName = 'OpenBotPowerManagerWake'
        try { Invoke-Uninstall -RequestName $req -AcknowledgedName $ack -ResumeName $res -ResumedName $resd -CompleteName $cmp -ShutdownCompleteName $sd -TimeoutSeconds 1 | Out-Null; throw 'uninstall should fail for rollback restart test' }
        catch { if ($_.Exception.Message -notmatch 'synthetic unregister failure') { throw } }
        Wait-Job $ackWorker | Out-Null
        Assert ($ackWorker.State -eq 'Completed') 'synthetic rollback ACK worker did not finish'
        Remove-Job $ackWorker
        Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'rollback did not restore startup task'
        Assert ($global:TestStartCalls -eq 2) 'monitor was not restarted after task rollback (install calls Start-ScheduledTask once, rollback restart calls TestMonitorRestartAction once)'
        Assert ($global:TestStartedCommand[0] -eq $exe -and $global:TestStartedCommand[1] -eq '--monitor') 'rollback started a non-synthetic or non-monitor command'
    } finally {
        $reqEv.Dispose(); $ackEv.Dispose(); $resEv.Dispose(); $resdEv.Dispose(); $cmpEv.Dispose(); $sdEv.Dispose()
    }
    Write-Output 'PASS: rollback after monitor stop request restarts only the saved synthetic monitor command'

    # Install starts monitor immediately and rolls back on Start-ScheduledTask failure.
    $exe = Reset-Sandbox
    $global:TestFailStartName = 'OpenBotPowerManagerStartup'
    function global:TestStart-ScheduledTask { [CmdletBinding()] param([string]$TaskName) $global:TestTaskCalls++; $global:TestStartCalls++; if (-not $global:TestTaskStore.ContainsKey($TaskName)) { throw "Cannot start absent synthetic task $TaskName" }; if ($global:TestFailStartName -eq $TaskName) { $global:TestFailStartName = $null; throw "Injected isolated failure for $TaskName" } }
    try { Invoke-Install $exe | Out-Null; throw 'install should fail at injected Start-ScheduledTask' } catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert ($global:TestStartCalls -eq 1) 'Start-ScheduledTask was not called during install'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'startup task remained after Start-ScheduledTask rollback'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'wake task remained after Start-ScheduledTask rollback'
    Write-Output 'PASS: install starts monitor immediately and rolls back on Start-ScheduledTask failure'

    # Legacy manifest without installedXml is accepted when current tasks carry the OpenBot v1 signature (upgrade).
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $manifestPath = Join-Path $sandbox 'backup\manifest.json'
    $manifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
    $manifest.tasks.OpenBotPowerManagerStartup.installedXml = $null
    $manifest.tasks.OpenBotPowerManagerWake.installedXml = $null
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    Invoke-Install $exe | Out-Null
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'upgrade rejected startup task without installedXml'
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'upgrade rejected wake task without installedXml'
    Invoke-Uninstall | Out-Null
    Write-Output 'PASS: legacy manifest without installedXml accepted for upgrade with OpenBot v1 signature'

    # Legacy manifest without installedXml is accepted for uninstall when current tasks carry OpenBot v1 signature.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $manifestPath = Join-Path $sandbox 'backup\manifest.json'
    $manifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
    $manifest.tasks.OpenBotPowerManagerStartup.installedXml = $null
    $manifest.tasks.OpenBotPowerManagerWake.installedXml = $null
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'uninstall kept startup task with legacy manifest'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall kept wake task with legacy manifest'
    Write-Output 'PASS: legacy manifest without installedXml accepted for uninstall with OpenBot v1 signature'

    # Unrecognized task (wrong description) is refused without mutation in install.
    $exe = Reset-Sandbox
    $foreignStartup = (New-ForeignXml 'foreign startup')
    $foreignWake = (New-ForeignXml 'foreign wake')
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = $foreignStartup }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $foreignWake }
    try { Invoke-Install $exe | Out-Null; throw 'install should reject unrecognized tasks' } catch { if ($_.Exception.Message -notmatch 'Refusing first install over an existing OpenBot task') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerStartup'].Xml -ceq $foreignStartup -and $global:TestTaskStore['OpenBotPowerManagerWake'].Xml -ceq $foreignWake) 'install mutated unrecognized tasks'
    Write-Output 'PASS: install refuses unrecognized tasks without mutation'

    # Modified task (different XML but same name) is refused without mutation in install (first install collision).
    $exe = Reset-Sandbox
    $modifiedXml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>modified</UserId></LogonTrigger></Triggers>
</Task>
"@
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = $modifiedXml }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $modifiedXml }
    try { Invoke-Install $exe | Out-Null; throw 'install should reject modified tasks' } catch { if ($_.Exception.Message -notmatch 'Refusing first install over an existing OpenBot task') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerStartup'].Xml -ceq $modifiedXml) 'install mutated modified startup task'
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -ceq $modifiedXml) 'install mutated modified wake task'
    Write-Output 'PASS: install refuses modified tasks without mutation (first install collision)'

    # Modified task is refused without mutation in install (upgrade with manifest).
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $modifiedXml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>modified</UserId></LogonTrigger></Triggers>
</Task>
"@
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = $modifiedXml }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $modifiedXml }
    try { Invoke-Install $exe | Out-Null; throw 'install should reject modified tasks on upgrade' } catch { if ($_.Exception.Message -notmatch 'Refusing to replace task whose XML differs from the last verified installation') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerStartup'].Xml -ceq $modifiedXml) 'install mutated modified startup task on upgrade'
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -ceq $modifiedXml) 'install mutated modified wake task on upgrade'
    Write-Output 'PASS: install refuses modified tasks without mutation (upgrade with manifest)'

    # Modified task is refused without mutation in uninstall.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $modifiedXml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>modified</UserId></LogonTrigger></Triggers>
</Task>
"@
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = $modifiedXml }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $modifiedXml }
    try { Invoke-Uninstall | Out-Null; throw 'uninstall should reject modified tasks' } catch { if ($_.Exception.Message -notmatch 'Refusing to remove task whose XML differs from the last verified installation') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerStartup'].Xml -ceq $modifiedXml) 'uninstall mutated modified startup task'
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -ceq $modifiedXml) 'uninstall mutated modified wake task'
    Write-Output 'PASS: uninstall refuses modified tasks without mutation'

    # WakeTasks.UpdatedXml adds dynamic OpenBotDue* triggers with DisableFormatting; upgrade and uninstall must accept it.
    Add-Type -AssemblyName System.Xml.Linq
    function ConvertTo-WakeTasksUpdatedXml([string]$OriginalXml, [string[]]$Boundaries) {
        $doc = [System.Xml.Linq.XDocument]::Parse($OriginalXml)
        $ns = $doc.Root.Name.Namespace
        $triggers = $doc.Root.Element($ns + 'Triggers')
        foreach ($existing in @($triggers.Elements($ns + 'TimeTrigger') | Where-Object {
            $idAttr = $_.Attribute('id')
            $null -ne $idAttr -and $idAttr.Value.StartsWith('OpenBotDue', [System.StringComparison]::Ordinal)
        })) {
            $existing.Remove()
        }
        for ($i = 0; $i -lt $Boundaries.Count; $i++) {
            $trigger = [System.Xml.Linq.XElement]::new($ns + 'TimeTrigger',
                [System.Xml.Linq.XAttribute]::new('id', "OpenBotDue$($i + 1)"),
                [System.Xml.Linq.XElement]::new($ns + 'StartBoundary', $Boundaries[$i]),
                [System.Xml.Linq.XElement]::new($ns + 'Enabled', $true))
            $triggers.Add($trigger)
        }
        return $doc.ToString([System.Xml.Linq.SaveOptions]::DisableFormatting)
    }

    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $wakeWithDue = ConvertTo-WakeTasksUpdatedXml $global:TestTaskStore['OpenBotPowerManagerWake'].Xml @('2030-01-02T10:00:00Z', '2030-01-03T12:00:00Z')
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $wakeWithDue }
    Invoke-Install $exe | Out-Null
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'upgrade dropped wake task after OpenBotDue* update'
    $wakeAfterUpgrade = ConvertTo-WakeTasksUpdatedXml $global:TestTaskStore['OpenBotPowerManagerWake'].Xml @('2030-01-04T08:00:00Z')
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $wakeAfterUpgrade }
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'uninstall kept startup task after OpenBotDue* update'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall kept wake task after OpenBotDue* update'
    Write-Output 'PASS: upgrade and uninstall accept WakeTasks.UpdatedXml OpenBotDue* triggers and DisableFormatting'

    # Non-OpenBotDue* changes alongside OpenBotDue* triggers must still be rejected on upgrade and uninstall.
    $exe = Reset-Sandbox
    Invoke-Install $exe | Out-Null
    $tamperedWake = (ConvertTo-WakeTasksUpdatedXml $global:TestTaskStore['OpenBotPowerManagerWake'].Xml @('2030-01-02T10:00:00Z')).Replace('--wake', '--tampered')
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $tamperedWake }
    try { Invoke-Install $exe | Out-Null; throw 'upgrade should reject wake task with non-OpenBotDue* modification' }
    catch { if ($_.Exception.Message -notmatch 'Refusing to replace task whose XML differs from the last verified installation') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -ceq $tamperedWake) 'upgrade mutated wake task with non-OpenBotDue* modification'
    try { Invoke-Uninstall | Out-Null; throw 'uninstall should reject wake task with non-OpenBotDue* modification' }
    catch { if ($_.Exception.Message -notmatch 'Refusing to remove task whose XML differs from the last verified installation') { throw } }
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -ceq $tamperedWake) 'uninstall mutated wake task with non-OpenBotDue* modification'
    Write-Output 'PASS: upgrade and uninstall still reject non-OpenBotDue* modifications even when OpenBotDue* triggers exist'

    # Query access/permission errors and unrelated ObjectNotFound IDs fail closed during install.
    $exe = Reset-Sandbox
    $global:TestGetTaskErrorOverride = {
        param($Name)
        [System.Management.Automation.ErrorRecord]::new(
            [Microsoft.PowerShell.Cmdletization.Cim.CimJobException]::new("Acesso negado ao consultar tarefa '$Name'."),
            'CmdletizationQuery_PermissionDenied_TaskName',
            [System.Management.Automation.ErrorCategory]::PermissionDenied,
            $Name)
    }
    try { Invoke-Install $exe | Out-Null; throw 'install should fail on CimJobException PermissionDenied' }
    catch { if ($_.Exception.Message -notmatch 'Acesso negado ao consultar tarefa') { throw } }
    Assert ($global:TestRegisterCalls -eq 0) 'PermissionDenied query registered a task'
    Assert (-not (Test-Path (Join-Path $sandbox 'backup\manifest.json'))) 'PermissionDenied query wrote a backup manifest'

    $global:TestGetTaskErrorOverride = {
        param($Name)
        [System.Management.Automation.ErrorRecord]::new(
            [Microsoft.PowerShell.Cmdletization.Cim.CimJobException]::new("Objeto inesperado não encontrado para '$Name'."),
            'UnexpectedQueryObjectNotFound',
            [System.Management.Automation.ErrorCategory]::ObjectNotFound,
            $Name)
    }
    try { Invoke-Install $exe | Out-Null; throw 'install should fail on unrelated ObjectNotFound error ID' }
    catch { if ($_.Exception.Message -notmatch 'Objeto inesperado não encontrado') { throw } }
    $global:TestGetTaskErrorOverride = $null
    Assert ($global:TestRegisterCalls -eq 0) 'unrelated ObjectNotFound query registered a task'
    Assert (-not (Test-Path (Join-Path $sandbox 'backup\manifest.json'))) 'unrelated ObjectNotFound query wrote a backup manifest'
    Write-Output 'PASS: CimJobException PermissionDenied and unrelated ObjectNotFound IDs fail closed without task or manifest mutation'

    # Realistic ScheduledTasks XML normalization (URI, empty SecurityDescriptor, SID, omitted defaults, IdleSettings, UseUnifiedSchedulingEngine, reordered elements) passes install, upgrade, uninstall, and rollback.
    $exe = Reset-Sandbox
    $global:TestNormalizeOnRegister = $true
    $global:TestTaskStore['OrcaPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerStartup'; Xml = (New-OriginalXml 'legacy startup') }
    $global:TestTaskStore['OrcaPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerWake'; Xml = (New-OriginalXml 'legacy wake') }
    $legacyOrca = @($global:TestTaskStore['OrcaPowerManagerStartup'].Xml, $global:TestTaskStore['OrcaPowerManagerWake'].Xml)
    Invoke-Install $exe | Out-Null
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup') -and $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'realistic scheduler normalization failed install'
    Invoke-Install $exe | Out-Null
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup') -and -not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'realistic scheduler normalization failed uninstall'
    Assert ($global:TestTaskStore['OrcaPowerManagerStartup'].Xml -ceq $legacyOrca[0] -and $global:TestTaskStore['OrcaPowerManagerWake'].Xml -ceq $legacyOrca[1]) 'realistic normalization test touched Orca tasks'

    # Partial task state (Startup present with realistic scheduler XML, Wake absent, manifest existed=false) succeeds on upgrade, uninstall, and rollback.
    $exe = Reset-Sandbox
    $global:TestNormalizeOnRegister = $true
    $global:TestFailRegisterName = 'OpenBotPowerManagerWake'
    try { Invoke-Install $exe | Out-Null; throw 'install should fail on second task for rollback test' }
    catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'rollback failed to remove Startup task with realistic scheduler XML'

    # Seed exact partial failure state (Startup present with realistic XML + installedXml in manifest, Wake absent) and test upgrade.
    $exe = Reset-Sandbox
    $global:TestNormalizeOnRegister = $true
    Invoke-Install $exe | Out-Null
    $global:TestTaskStore.Remove('OpenBotPowerManagerWake') | Out-Null
    $manifestPath = Join-Path $sandbox 'backup\manifest.json'
    $partialManifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
    $partialManifest.tasks.OpenBotPowerManagerWake.PSObject.Properties.Remove('installedXml')
    $partialManifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    $global:TestTaskStore['OrcaPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OrcaPowerManagerStartup'; Xml = (New-OriginalXml 'legacy startup') }
    Invoke-Install $exe | Out-Null
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup') -and $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'upgrade over partial task state failed'
    Assert ($global:TestTaskStore['OrcaPowerManagerStartup'].Xml -ceq (New-OriginalXml 'legacy startup')) 'upgrade over partial task state touched Orca task'

    # Seed partial failure state again and test uninstall.
    $global:TestTaskStore.Remove('OpenBotPowerManagerWake') | Out-Null
    $partialManifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
    $partialManifest.tasks.OpenBotPowerManagerWake.PSObject.Properties.Remove('installedXml')
    $partialManifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup') -and -not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall over partial task state failed'
    Assert ($global:TestTaskStore['OrcaPowerManagerStartup'].Xml -ceq (New-OriginalXml 'legacy startup')) 'uninstall over partial task state touched Orca task'
    Write-Output 'PASS: realistic ScheduledTasks XML normalization and partial-task upgrade/uninstall/rollback succeed'

    # Strict semantic validation rejects mutations in Action, Identity/RunLevel, Trigger, and relevant Settings.
    $exe = Reset-Sandbox
    $global:TestNormalizeOnRegister = $true
    Invoke-Install $exe | Out-Null
    $baseStartup = $global:TestTaskStore['OpenBotPowerManagerStartup'].Xml
    $baseWake = $global:TestTaskStore['OpenBotPowerManagerWake'].Xml
    foreach ($mutation in @(
        @{ Name = 'OpenBotPowerManagerStartup'; Xml = $baseStartup.Replace('--monitor', '--tampered'); ExpectedError = 'Refusing to replace task' },
        @{ Name = 'OpenBotPowerManagerStartup'; Xml = $baseStartup.Replace('<LogonType>InteractiveToken</LogonType>', '<LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel>'); ExpectedError = 'Refusing to replace task' },
        @{ Name = 'OpenBotPowerManagerStartup'; Xml = $baseStartup.Replace('<LogonTrigger>', '<LogonTrigger><Enabled>false</Enabled>'); ExpectedError = 'Refusing to replace task' },
        @{ Name = 'OpenBotPowerManagerStartup'; Xml = $baseStartup.Replace('<StopOnIdleEnd>true</StopOnIdleEnd>', '<StopOnIdleEnd>false</StopOnIdleEnd>'); ExpectedError = 'Refusing to replace task' },
        @{ Name = 'OpenBotPowerManagerWake'; Xml = $baseWake.Replace('<WakeToRun>true</WakeToRun>', ''); ExpectedError = 'Refusing to replace task' },
        @{ Name = 'OpenBotPowerManagerWake'; Xml = $baseWake.Replace('<Interval>P1D</Interval>', '<Interval>PT12H</Interval>'); ExpectedError = 'Refusing to replace task' }
    )) {
        $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = $baseStartup }
        $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $baseWake }
        $global:TestTaskStore[$mutation.Name] = [pscustomobject]@{ TaskName = $mutation.Name; Xml = $mutation.Xml }
        try { Invoke-Install $exe | Out-Null; throw "strict validation should have rejected mutation on $($mutation.Name)" }
        catch { if ($_.Exception.Message -notmatch $mutation.ExpectedError) { throw } }
    }
    Assert ($baseWake -match '<Interval>P1D</Interval>') 'realistic Wake fixture did not normalize PT24H to P1D'
    Assert ($baseWake -match '<StartBoundary>[^<]+([+-]\d{2}:\d{2})</StartBoundary>') 'realistic Wake fixture did not convert StartBoundary to local offset'
    $global:TestTaskStore['OpenBotPowerManagerStartup'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerStartup'; Xml = $baseStartup }
    $global:TestTaskStore['OpenBotPowerManagerWake'] = [pscustomobject]@{ TaskName = 'OpenBotPowerManagerWake'; Xml = $baseWake }
    Invoke-Install $exe | Out-Null
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall failed over realistic P1D Wake fixture'
    Write-Output 'PASS: strict semantic validation rejects Action, Principal, Trigger, WakeToRun, and IdleSettings mutations (and accepts P1D/local-offset Wake export)'

    # First-install complete rollback leaves no manifest.json; subsequent first install succeeds.
    $exe = Reset-Sandbox
    $global:TestNormalizeOnRegister = $true
    $global:TestFailRegisterName = 'OpenBotPowerManagerWake'
    try { Invoke-Install $exe | Out-Null; throw 'first install should fail on Wake' }
    catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'first install rollback left startup task'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'first install rollback left wake task'
    Assert (-not (Test-Path -LiteralPath (Join-Path $sandbox 'backup\manifest.json'))) 'first install complete rollback left manifest.json'
    Invoke-Install $exe | Out-Null
    Assert (Test-Path -LiteralPath (Join-Path $sandbox 'backup\manifest.json')) 'subsequent first install did not create manifest.json'
    Write-Output 'PASS: first-install complete rollback removes manifest.json and allows clean retry'

    # First-install partial rollback (Startup unregister fails) persists manifest.json only for remaining task; retry and uninstall succeed.
    $exe = Reset-Sandbox
    $global:TestNormalizeOnRegister = $true
    $global:TestFailRegisterName = 'OpenBotPowerManagerWake'
    $global:TestFailUnregisterName = 'OpenBotPowerManagerStartup'
    try { Invoke-Install $exe | Out-Null; throw 'first install should fail on Wake' }
    catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup')) 'partial rollback test expected Startup to remain'
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'partial rollback test expected Wake to be absent'
    $partialFirstManifestPath = Join-Path $sandbox 'backup\manifest.json'
    Assert (Test-Path -LiteralPath $partialFirstManifestPath) 'first install partial rollback did not persist manifest.json'
    $partialFirstManifest = Get-Content -Raw $partialFirstManifestPath | ConvertFrom-Json
    Assert (-not [string]::IsNullOrWhiteSpace($partialFirstManifest.tasks.OpenBotPowerManagerStartup.installedXml)) 'partial rollback manifest missing Startup installedXml'
    Assert ([string]::IsNullOrWhiteSpace($partialFirstManifest.tasks.OpenBotPowerManagerWake.installedXml)) 'partial rollback manifest should not have Wake installedXml'
    Invoke-Install $exe | Out-Null
    Assert ($global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup') -and $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'retry after first-install partial rollback failed'
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup') -and -not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall after first-install partial rollback retry failed'
    Write-Output 'PASS: first-install partial rollback keeps coherent manifest and allows retry/uninstall'

    # Upgrade to a different executable (exe1 -> exe2) with injected Wake and Start failures keeps tasks and manifest coherent on exe1, allowing retry and uninstall.
    $exe1 = Reset-Sandbox
    $global:TestNormalizeOnRegister = $true
    $exe2Dir = Join-Path $sandbox 'app-v2'
    New-Item -ItemType Directory -Force -Path $exe2Dir | Out-Null
    $exe2 = Join-Path $exe2Dir 'OrcaPowerManager.exe'
    Set-Content -LiteralPath $exe2 -Value 'exe2'
    Invoke-Install $exe1 | Out-Null
    $manifestPath = Join-Path $sandbox 'backup\manifest.json'
    $exe1Escaped = [System.Security.SecurityElement]::Escape($exe1)
    $exe2Escaped = [System.Security.SecurityElement]::Escape($exe2)

    # Failure at Wake registration during upgrade
    $global:TestFailRegisterName = 'OpenBotPowerManagerWake'
    $wakeFailWarnings = @()
    try { & $installer -Executable $exe2 -BackupDirectory (Join-Path $sandbox 'backup') -TaskModulePath (Join-Path $sandbox 'IsolatedTaskProvider.psm1') -WarningVariable +wakeFailWarnings -WarningAction SilentlyContinue | Out-Null; throw 'upgrade should fail on Wake registration' }
    catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert ($wakeFailWarnings.Count -eq 0) "upgrade Wake rollback emitted unexpected warnings: $($wakeFailWarnings -join '; ')"
    $mAfterWakeFail = Get-Content -Raw $manifestPath | ConvertFrom-Json
    foreach ($tName in @('OpenBotPowerManagerStartup', 'OpenBotPowerManagerWake')) {
        Assert ($global:TestTaskStore[$tName].Xml -match [regex]::Escape($exe1Escaped)) "task $tName did not roll back to exe1 after Wake failure"
        Assert ($global:TestTaskStore[$tName].Xml -notmatch [regex]::Escape($exe2Escaped)) "task $tName still references exe2 after Wake failure"
        Assert ($mAfterWakeFail.tasks.$tName.installedXml -match [regex]::Escape($exe1Escaped)) "manifest $tName installedXml did not remain exe1 after Wake failure"
        Assert ($mAfterWakeFail.tasks.$tName.installedXml -notmatch [regex]::Escape($exe2Escaped)) "manifest $tName installedXml leaked exe2 after Wake failure"
    }

    # Failure at Start-ScheduledTask during upgrade
    $global:TestFailStartName = 'OpenBotPowerManagerStartup'
    $startFailWarnings = @()
    try { & $installer -Executable $exe2 -BackupDirectory (Join-Path $sandbox 'backup') -TaskModulePath (Join-Path $sandbox 'IsolatedTaskProvider.psm1') -WarningVariable +startFailWarnings -WarningAction SilentlyContinue | Out-Null; throw 'upgrade should fail on Start-ScheduledTask' }
    catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert ($startFailWarnings.Count -eq 0) "upgrade Start rollback emitted unexpected warnings: $($startFailWarnings -join '; ')"
    $mAfterStartFail = Get-Content -Raw $manifestPath | ConvertFrom-Json
    foreach ($tName in @('OpenBotPowerManagerStartup', 'OpenBotPowerManagerWake')) {
        Assert ($global:TestTaskStore[$tName].Xml -match [regex]::Escape($exe1Escaped)) "task $tName did not roll back to exe1 after Start failure"
        Assert ($global:TestTaskStore[$tName].Xml -notmatch [regex]::Escape($exe2Escaped)) "task $tName still references exe2 after Start failure"
        Assert ($mAfterStartFail.tasks.$tName.installedXml -match [regex]::Escape($exe1Escaped)) "manifest $tName installedXml did not remain exe1 after Start failure"
        Assert ($mAfterStartFail.tasks.$tName.installedXml -notmatch [regex]::Escape($exe2Escaped)) "manifest $tName installedXml leaked exe2 after Start failure"
    }

    # Retry upgrade to exe2 and uninstall must both succeed.
    Invoke-Install $exe2 | Out-Null
    $mAfterRetry = Get-Content -Raw $manifestPath | ConvertFrom-Json
    foreach ($tName in @('OpenBotPowerManagerStartup', 'OpenBotPowerManagerWake')) {
        Assert ($global:TestTaskStore[$tName].Xml -match [regex]::Escape($exe2Escaped)) "retry upgrade did not update task $tName to exe2"
        Assert ($mAfterRetry.tasks.$tName.installedXml -match [regex]::Escape($exe2Escaped)) "retry upgrade did not commit exe2 to manifest for $tName"
    }
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup') -and -not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall after failed-then-retried upgrade failed'
    Write-Output 'PASS: upgrade failure (Wake and Start) with different Executable keeps tasks and manifest coherent on exe1 and allows retry/uninstall'

    # Partial rollback during upgrade (Startup rollback fails -> stays exe2, Wake rolls back to exe1) updates manifest per-task coherently and allows retry/uninstall.
    $exe1 = Reset-Sandbox
    $global:TestNormalizeOnRegister = $true
    $exe2Dir = Join-Path $sandbox 'app-v2'
    New-Item -ItemType Directory -Force -Path $exe2Dir | Out-Null
    $exe2 = Join-Path $exe2Dir 'OrcaPowerManager.exe'
    Set-Content -LiteralPath $exe2 -Value 'exe2'
    Invoke-Install $exe1 | Out-Null
    $manifestPath = Join-Path $sandbox 'backup\manifest.json'
    $exe1Escaped = [System.Security.SecurityElement]::Escape($exe1)
    $exe2Escaped = [System.Security.SecurityElement]::Escape($exe2)
    $global:TestFailStartName = 'OpenBotPowerManagerStartup'
    $global:TestFailRegisterName = 'OpenBotPowerManagerStartup'
    # Let initial Register-ScheduledTask succeed for both Startup and Wake; fail Start-ScheduledTask, then fail Startup rollback Register-ScheduledTask.
    $regCallsBefore = $global:TestRegisterCalls
    $global:TestFailRegisterName = $null
    function global:TestRegister-ScheduledTask {
        [CmdletBinding()] param([string]$TaskName, [string]$Xml, [bool]$Force)
        $global:TestTaskCalls = $global:TestTaskCalls + 1
        $global:TestRegisterCalls = $global:TestRegisterCalls + 1
        if ($global:TestRegisterCalls -gt ($regCallsBefore + 2) -and $TaskName -eq 'OpenBotPowerManagerStartup') {
            throw "Injected rollback failure for $TaskName"
        }
        [xml]$Xml | Out-Null
        $storedXml = if ($global:TestNormalizeOnRegister) { ConvertTo-RealisticScheduledTaskXml $TaskName $Xml } else { $Xml }
        $global:TestTaskStore[$TaskName] = [pscustomobject]@{ TaskName = $TaskName; Xml = $storedXml }
    }
    $partialRollbackWarnings = @()
    try { & $installer -Executable $exe2 -BackupDirectory (Join-Path $sandbox 'backup') -TaskModulePath (Join-Path $sandbox 'IsolatedTaskProvider.psm1') -WarningVariable +partialRollbackWarnings -WarningAction SilentlyContinue | Out-Null; throw 'upgrade should fail on Start-ScheduledTask' }
    catch { if ($_.Exception.Message -notmatch 'Injected isolated failure') { throw } }
    Assert ($partialRollbackWarnings.Count -eq 1 -and ([string]$partialRollbackWarnings[0]) -eq 'Rollback of OpenBotPowerManagerStartup failed: RuntimeException') "partial upgrade rollback emitted unexpected warnings: $($partialRollbackWarnings -join '; ')"
    # Restore default TestRegister-ScheduledTask
    function global:TestRegister-ScheduledTask {
        [CmdletBinding()] param([string]$TaskName, [string]$Xml, [bool]$Force)
        $global:TestTaskCalls = $global:TestTaskCalls + 1
        $global:TestRegisterCalls = $global:TestRegisterCalls + 1
        if ($global:TestEmitRegisterError) { $global:TestEmitRegisterError = $false; $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new([Exception]::new('synthetic non-terminating registration failure'), 'SyntheticRegisterFailure', [System.Management.Automation.ErrorCategory]::InvalidOperation, $TaskName)); return }
        if ($global:TestFailRegisterName -eq $TaskName) { $global:TestFailRegisterName = $null; throw "Injected isolated failure for $TaskName" }
        [xml]$Xml | Out-Null
        $storedXml = if ($global:TestNormalizeOnRegister) { ConvertTo-RealisticScheduledTaskXml $TaskName $Xml } else { $Xml }
        $global:TestTaskStore[$TaskName] = [pscustomobject]@{ TaskName = $TaskName; Xml = $storedXml }
    }
    $mPartialUpgrade = Get-Content -Raw $manifestPath | ConvertFrom-Json
    Assert ($global:TestTaskStore['OpenBotPowerManagerStartup'].Xml -match [regex]::Escape($exe2Escaped)) 'partial upgrade rollback test expected Startup to remain exe2'
    Assert ($global:TestTaskStore['OpenBotPowerManagerWake'].Xml -match [regex]::Escape($exe1Escaped)) 'partial upgrade rollback test expected Wake to roll back to exe1'
    Assert ($mPartialUpgrade.tasks.OpenBotPowerManagerStartup.installedXml -match [regex]::Escape($exe2Escaped)) 'partial upgrade rollback manifest did not record exe2 for Startup'
    Assert ($mPartialUpgrade.tasks.OpenBotPowerManagerWake.installedXml -match [regex]::Escape($exe1Escaped)) 'partial upgrade rollback manifest did not keep exe1 for Wake'
    Invoke-Install $exe2 | Out-Null
    Invoke-Uninstall | Out-Null
    Assert (-not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerStartup') -and -not $global:TestTaskStore.ContainsKey('OpenBotPowerManagerWake')) 'uninstall after partial upgrade rollback failed'
    Write-Output 'PASS: partial upgrade rollback reconciles manifest per-task and allows retry/uninstall'

} finally {
    $env:LOCALAPPDATA = $oldLocalAppData
    $env:ORCAPOWERMANAGER_TEST_PROVIDER = $oldTestProvider
    if (Test-Path -LiteralPath $sandbox) { Remove-Item -LiteralPath $sandbox -Recurse -Force }
    Remove-Item Function:\TestGet-ScheduledTask, Function:\TestExport-ScheduledTask, Function:\TestRegister-ScheduledTask, Function:\TestUnregister-ScheduledTask -ErrorAction SilentlyContinue
    Remove-Variable TestTaskStore, TestFailRegisterName, TestTaskCalls, TestFailGetTask, TestGetTaskErrorOverride, TestNotFoundAsError, TestEmitRegisterError, TestFailUnregisterName, TestStartCalls, TestRegisterCalls, TestUnregisterCalls, TestStartedCommand -Scope Global -ErrorAction SilentlyContinue
}
