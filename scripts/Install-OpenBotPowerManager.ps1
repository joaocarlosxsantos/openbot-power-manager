[CmdletBinding()]
param(
    [string]$Executable,
    [string]$BackupDirectory = (Join-Path $env:LOCALAPPDATA 'OrcaPowerManager\task-backup'),
    [string]$TaskModuleName = 'ScheduledTasks',
    [string]$TaskModulePath
)

$ErrorActionPreference = 'Stop'
if (-not $PSBoundParameters.ContainsKey('Executable')) {
    $scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
    $Executable = Join-Path $scriptDir '..\src\OrcaPowerManager\bin\Release\net8.0-windows\OrcaPowerManager.exe'
}
$startupName = 'OpenBotPowerManagerStartup'
$wakeName = 'OpenBotPowerManagerWake'
$taskNames = @($startupName, $wakeName)

function Invoke-TaskCommand([string]$Name, [hashtable]$Arguments) {
    if ($TaskModulePath) {
        if ($env:ORCAPOWERMANAGER_TEST_PROVIDER -ne '1') { throw 'TaskModulePath is available only to the isolated test provider.' }
        $module = Import-Module -Name $TaskModulePath -PassThru -ErrorAction Stop
    } else {
        if ($TaskModuleName -cne 'ScheduledTasks') { throw 'Only the Windows ScheduledTasks module is accepted for normal operation.' }
        $module = Import-Module -Name 'ScheduledTasks' -PassThru -ErrorAction Stop
    }
    $command = Get-Command -Name $Name -Module $module.Name -ErrorAction Stop
    if ($command.CommandType -notin @('Function', 'Cmdlet')) { throw "$Name is not an exported task command from $($module.Name)." }
    $Arguments['ErrorAction'] = 'Continue'
    $Arguments['ErrorVariable'] = 'taskCommandErrors'
    $taskCommandErrors = @()
    try { $result = & $command @Arguments } catch { throw }
    if ($taskCommandErrors.Count -gt 0) { throw $taskCommandErrors[0] }
    return $result
}

function Test-TaskNotFoundError($ErrorRecord) {
    if ($null -eq $ErrorRecord -or $null -eq $ErrorRecord.CategoryInfo) { return $false }
    if ($ErrorRecord.CategoryInfo.Category -ne [System.Management.Automation.ErrorCategory]::ObjectNotFound) { return $false }
    $id = [string]$ErrorRecord.FullyQualifiedErrorId
    return ($id -match '^(CmdletizationQuery_NotFound(?:_[A-Za-z0-9]+)?|ScheduledTaskNotFound|NoMSFT_ScheduledTaskObjectsFound)(,|$)')
}

function Get-ExistingTaskXml([string]$Name) {
    try {
        $task = Invoke-TaskCommand 'Get-ScheduledTask' @{ TaskName = $Name; ErrorAction = 'Stop' }
    } catch {
        if (Test-TaskNotFoundError $_) { return $null }
        throw
    }
    if ($null -eq $task) { return $null }
    $xml = [string](Invoke-TaskCommand 'Export-ScheduledTask' @{ TaskName = $Name; ErrorAction = 'Stop' })
    if ([string]::IsNullOrWhiteSpace($xml)) { throw "Export of task $Name returned empty XML." }
    return $xml
}

function Resolve-TaskIdentity([string]$Identity) {
    if ([string]::IsNullOrWhiteSpace($Identity)) { return '' }
    $trimmed = $Identity.Trim()
    try {
        if ($trimmed -match '^S-1-\d+(-\d+)+$') {
            return ([System.Security.Principal.SecurityIdentifier]::new($trimmed)).Value
        }
        return ([System.Security.Principal.NTAccount]$trimmed).Translate([System.Security.Principal.SecurityIdentifier]).Value
    } catch {
        return $trimmed
    }
}

function ConvertTo-NormalizedTaskDuration([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return '' }
    $trimmed = $Value.Trim()
    try {
        $ts = [System.Xml.XmlConvert]::ToTimeSpan($trimmed)
        return [System.Xml.XmlConvert]::ToString($ts)
    } catch {
        return $trimmed
    }
}

function ConvertTo-NormalizedTaskDateTime([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return '' }
    $trimmed = $Value.Trim()
    try {
        $dto = [DateTimeOffset]::Parse($trimmed, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind)
        return $dto.ToUniversalTime().ToString('O', [System.Globalization.CultureInfo]::InvariantCulture)
    } catch {
        return $trimmed
    }
}

function ConvertTo-NormalizedTaskDuration([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return '' }
    $trimmed = $Value.Trim()
    try {
        $ts = [System.Xml.XmlConvert]::ToTimeSpan($trimmed)
        return [System.Xml.XmlConvert]::ToString($ts)
    } catch {
        return $trimmed
    }
}

function Get-ChildElementList([System.Xml.XmlElement]$Parent) {
    if ($null -eq $Parent) { return ,@([System.Xml.XmlElement[]]@()) }
    return ,@([System.Xml.XmlElement[]]@($Parent.ChildNodes | Where-Object { $_ -is [System.Xml.XmlElement] }))
}

function Get-CanonicalXmlString([System.Xml.XmlElement]$Element) {
    if ($null -eq $Element) { return '' }
    $attrs = @($Element.Attributes | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ';'
    $children = Get-ChildElementList $Element
    if ($children.Count -eq 0) {
        return "$($Element.LocalName)[$attrs]=$($Element.InnerText)"
    }
    $childText = @($children | ForEach-Object { Get-CanonicalXmlString $_ } | Sort-Object) -join '|'
    return "$($Element.LocalName)[$attrs]{$childText}"
}

function Get-CanonicalTriggerString([System.Xml.XmlElement]$Trigger) {
    $attrs = @($Trigger.Attributes | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ';'
    $props = @{}
    foreach ($child in (Get-ChildElementList $Trigger)) {
        switch ($child.LocalName) {
            'Enabled' { $props['Enabled'] = $child.InnerText.Trim() }
            'UserId' { $props['UserId'] = Resolve-TaskIdentity $child.InnerText }
            'StartBoundary' { $props['StartBoundary'] = ConvertTo-NormalizedTaskDateTime $child.InnerText }
            'EndBoundary' { $props['EndBoundary'] = ConvertTo-NormalizedTaskDateTime $child.InnerText }
            'Repetition' {
                $repProps = @{}
                foreach ($repChild in (Get-ChildElementList $child)) {
                    $repVal = $repChild.InnerText.Trim()
                    if ($repChild.LocalName -in @('Interval', 'Duration')) {
                        $repVal = ConvertTo-NormalizedTaskDuration $repVal
                    }
                    $repProps[$repChild.LocalName] = $repVal
                }
                if (-not $repProps.ContainsKey('StopAtDurationEnd')) { $repProps['StopAtDurationEnd'] = 'false' }
                $repText = @($repProps.Keys | Sort-Object | ForEach-Object { "$_=$($repProps[$_])" }) -join ';'
                $props['Repetition'] = "{$repText}"
            }
            default { $props[$child.LocalName] = Get-CanonicalXmlString $child }
        }
    }
    if (-not $props.ContainsKey('Enabled')) { $props['Enabled'] = 'true' }
    $body = @($props.Keys | Sort-Object | ForEach-Object { "$_=$($props[$_])" }) -join '|'
    return "$($Trigger.LocalName)[$attrs]{$body}"
}

function Get-CanonicalPrincipalString([System.Xml.XmlElement]$Principal) {
    $attrs = @($Principal.Attributes | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ';'
    $props = @{}
    foreach ($child in (Get-ChildElementList $Principal)) {
        switch ($child.LocalName) {
            'UserId' { $props['UserId'] = Resolve-TaskIdentity $child.InnerText }
            'GroupId' { $props['GroupId'] = Resolve-TaskIdentity $child.InnerText }
            'RunLevel' { $props['RunLevel'] = $child.InnerText.Trim() }
            'LogonType' { $props['LogonType'] = $child.InnerText.Trim() }
            default { $props[$child.LocalName] = Get-CanonicalXmlString $child }
        }
    }
    if (-not $props.ContainsKey('RunLevel')) { $props['RunLevel'] = 'LeastPrivilege' }
    $body = @($props.Keys | Sort-Object | ForEach-Object { "$_=$($props[$_])" }) -join '|'
    return "Principal[$attrs]{$body}"
}

function Get-EffectiveIdleSettingsMap([System.Xml.XmlElement]$IdleElement) {
    $map = @{
        'Duration'      = 'PT10M'
        'WaitTimeout'   = 'PT1H'
        'StopOnIdleEnd' = 'true'
        'RestartOnIdle' = 'false'
    }
    foreach ($child in (Get-ChildElementList $IdleElement)) {
        $val = $child.InnerText.Trim()
        if ($child.LocalName -in @('Duration', 'WaitTimeout')) {
            $val = ConvertTo-NormalizedTaskDuration $val
        }
        $map[$child.LocalName] = $val
    }
    return $map
}

function Test-SettingsEquivalent([System.Xml.XmlElement]$ExpectedSettings, [System.Xml.XmlElement]$ActualSettings, [switch]$Symmetric) {
    if ($null -eq $ExpectedSettings -and $null -eq $ActualSettings) { return $true }
    if ($null -eq $ExpectedSettings -or $null -eq $ActualSettings) { return $false }
    $defaults = @{
        'AllowStartOnDemand'              = 'true'
        'Enabled'                         = 'true'
        'Hidden'                          = 'false'
        'RunOnlyIfIdle'                   = 'false'
        'WakeToRun'                       = 'false'
        'AllowHardTerminate'              = 'true'
        'DisallowStartIfOnBatteries'      = 'true'
        'StopIfGoingOnBatteries'          = 'true'
        'StartWhenAvailable'              = 'false'
        'RunOnlyIfNetworkAvailable'       = 'false'
        'DisallowStartOnRemoteAppSession' = 'false'
        'MultipleInstancesPolicy'         = 'IgnoreNew'
        'ExecutionTimeLimit'              = 'PT72H'
        'Priority'                        = '7'
    }
    $expMap = @{}
    foreach ($child in (Get-ChildElementList $ExpectedSettings)) { $expMap[$child.LocalName] = $child }
    $actMap = @{}
    foreach ($child in (Get-ChildElementList $ActualSettings)) { $actMap[$child.LocalName] = $child }

    foreach ($key in $defaults.Keys) {
        $expVal = if ($expMap.ContainsKey($key)) { $expMap[$key].InnerText.Trim() } else { $defaults[$key] }
        $actVal = if ($actMap.ContainsKey($key)) { $actMap[$key].InnerText.Trim() } else { $defaults[$key] }
        if ($key -eq 'ExecutionTimeLimit') {
            $expVal = ConvertTo-NormalizedTaskDuration $expVal
            $actVal = ConvertTo-NormalizedTaskDuration $actVal
        }
        if ($expVal -cne $actVal) { return $false }
    }

    if ($expMap.ContainsKey('UseUnifiedSchedulingEngine') -and $actMap.ContainsKey('UseUnifiedSchedulingEngine')) {
        if ($expMap['UseUnifiedSchedulingEngine'].InnerText.Trim() -cne $actMap['UseUnifiedSchedulingEngine'].InnerText.Trim()) { return $false }
    } elseif ($expMap.ContainsKey('UseUnifiedSchedulingEngine')) {
        $expUnified = $expMap['UseUnifiedSchedulingEngine'].InnerText.Trim()
        if ($Symmetric) {
            if ($expUnified -cnotin @('true', 'false')) { return $false }
        } elseif ($expUnified -cne 'false') {
            return $false
        }
    } elseif ($actMap.ContainsKey('UseUnifiedSchedulingEngine')) {
        $actUnified = $actMap['UseUnifiedSchedulingEngine'].InnerText.Trim()
        if ($actUnified -cnotin @('true', 'false')) { return $false }
    }

    $expIdle = Get-EffectiveIdleSettingsMap $(if ($expMap.ContainsKey('IdleSettings')) { $expMap['IdleSettings'] } else { $null })
    $actIdle = Get-EffectiveIdleSettingsMap $(if ($actMap.ContainsKey('IdleSettings')) { $actMap['IdleSettings'] } else { $null })
    $allIdleKeys = @($expIdle.Keys + $actIdle.Keys | Select-Object -Unique)
    foreach ($k in $allIdleKeys) {
        if (-not $expIdle.ContainsKey($k) -or -not $actIdle.ContainsKey($k)) { return $false }
        if ($expIdle[$k] -cne $actIdle[$k]) { return $false }
    }

    if ($expMap.ContainsKey('RestartOnFailure') -ne $actMap.ContainsKey('RestartOnFailure')) { return $false }
    if ($expMap.ContainsKey('RestartOnFailure')) {
        if ((Get-CanonicalXmlString $expMap['RestartOnFailure']) -cne (Get-CanonicalXmlString $actMap['RestartOnFailure'])) { return $false }
    }

    $handled = @($defaults.Keys) + @('UseUnifiedSchedulingEngine', 'IdleSettings', 'RestartOnFailure')
    $extraExp = @($expMap.Keys | Where-Object { $_ -notin $handled } | Sort-Object)
    $extraAct = @($actMap.Keys | Where-Object { $_ -notin $handled } | Sort-Object)
    if ($extraExp.Count -ne $extraAct.Count) { return $false }
    for ($i = 0; $i -lt $extraExp.Count; $i++) {
        if ($extraExp[$i] -cne $extraAct[$i]) { return $false }
        if ((Get-CanonicalXmlString $expMap[$extraExp[$i]]) -cne (Get-CanonicalXmlString $actMap[$extraAct[$i]])) { return $false }
    }
    return $true
}

function Test-ActionsEquivalent([System.Xml.XmlElement]$ExpectedActions, [System.Xml.XmlElement]$ActualActions) {
    if ($null -eq $ExpectedActions -and $null -eq $ActualActions) { return $true }
    if ($null -eq $ExpectedActions -or $null -eq $ActualActions) { return $false }
    if ($ExpectedActions.GetAttribute('Context') -cne $ActualActions.GetAttribute('Context')) { return $false }
    $expChildren = Get-ChildElementList $ExpectedActions
    $actChildren = Get-ChildElementList $ActualActions
    if ($expChildren.Count -ne $actChildren.Count) { return $false }
    for ($i = 0; $i -lt $expChildren.Count; $i++) {
        if ($expChildren[$i].LocalName -cne $actChildren[$i].LocalName) { return $false }
        $expActionChildren = Get-ChildElementList $expChildren[$i]
        $actActionChildren = Get-ChildElementList $actChildren[$i]
        if ($expActionChildren.Count -ne $actActionChildren.Count) { return $false }
        for ($j = 0; $j -lt $expActionChildren.Count; $j++) {
            if ($expActionChildren[$j].LocalName -cne $actActionChildren[$j].LocalName) { return $false }
            if ($expActionChildren[$j].InnerText -cne $actActionChildren[$j].InnerText) { return $false }
        }
    }
    return $true
}

function Get-TaskXmlMismatch([xml]$Expected, [xml]$Actual, [string]$TaskName = '', [switch]$IgnoreOpenBotDue, [switch]$Symmetric) {
    $expTriggers = Get-ChildElementList ($Expected.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Triggers']"))
    $actTriggers = Get-ChildElementList ($Actual.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Triggers']"))
    if ($IgnoreOpenBotDue) {
        $expTriggers = @($expTriggers | Where-Object { -not ($_.LocalName -eq 'TimeTrigger' -and $_.GetAttribute('id').StartsWith('OpenBotDue', [System.StringComparison]::Ordinal)) })
        $actTriggers = @($actTriggers | Where-Object { -not ($_.LocalName -eq 'TimeTrigger' -and $_.GetAttribute('id').StartsWith('OpenBotDue', [System.StringComparison]::Ordinal)) })
    }
    if ($expTriggers.Count -ne $actTriggers.Count) { return 'Triggers' }
    $expTriggerCanonical = @($expTriggers | ForEach-Object { Get-CanonicalTriggerString $_ } | Sort-Object)
    $actTriggerCanonical = @($actTriggers | ForEach-Object { Get-CanonicalTriggerString $_ } | Sort-Object)
    for ($i = 0; $i -lt $expTriggerCanonical.Count; $i++) {
        if ($expTriggerCanonical[$i] -cne $actTriggerCanonical[$i]) { return 'Triggers' }
    }

    $expPrincipals = Get-ChildElementList ($Expected.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Principals']"))
    $actPrincipals = Get-ChildElementList ($Actual.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Principals']"))
    if ($expPrincipals.Count -ne $actPrincipals.Count) { return 'Principals' }
    $expPrincipalCanonical = @($expPrincipals | ForEach-Object { Get-CanonicalPrincipalString $_ } | Sort-Object)
    $actPrincipalCanonical = @($actPrincipals | ForEach-Object { Get-CanonicalPrincipalString $_ } | Sort-Object)
    for ($i = 0; $i -lt $expPrincipalCanonical.Count; $i++) {
        if ($expPrincipalCanonical[$i] -cne $actPrincipalCanonical[$i]) { return 'Principals' }
    }

    $expSettings = $Expected.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Settings']")
    $actSettings = $Actual.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Settings']")
    if (-not (Test-SettingsEquivalent $expSettings $actSettings -Symmetric:$Symmetric)) { return 'Settings' }

    $expActions = $Expected.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Actions']")
    $actActions = $Actual.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Actions']")
    if (-not (Test-ActionsEquivalent $expActions $actActions)) { return 'Actions' }

    $expData = $Expected.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Data']")
    $actData = $Actual.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Data']")
    if (($null -eq $expData) -ne ($null -eq $actData) -or ($null -ne $expData -and (Get-CanonicalXmlString $expData) -cne (Get-CanonicalXmlString $actData))) {
        return 'Data'
    }

    $expReg = $Expected.SelectSingleNode("/*[local-name()='Task']/*[local-name()='RegistrationInfo']")
    $actReg = $Actual.SelectSingleNode("/*[local-name()='Task']/*[local-name()='RegistrationInfo']")
    $expDesc = if ($null -eq $expReg) { $null } else { $expReg.SelectSingleNode("*[local-name()='Description']") }
    $actDesc = if ($null -eq $actReg) { $null } else { $actReg.SelectSingleNode("*[local-name()='Description']") }
    if (($null -eq $expDesc) -ne ($null -eq $actDesc) -or
        ($null -ne $expDesc -and $expDesc.InnerText -cne $actDesc.InnerText)) {
        return 'RegistrationInfo description'
    }
    $expRegMap = @{}; foreach ($c in (Get-ChildElementList $expReg)) { if ($c.LocalName -ne 'Description') { $expRegMap[$c.LocalName] = $c } }
    $actRegMap = @{}; foreach ($c in (Get-ChildElementList $actReg)) { if ($c.LocalName -ne 'Description') { $actRegMap[$c.LocalName] = $c } }
    if ($expRegMap.ContainsKey('URI') -and $actRegMap.ContainsKey('URI')) {
        if ($expRegMap['URI'].InnerText -cne $actRegMap['URI'].InnerText) { return 'RegistrationInfo' }
    } elseif ($expRegMap.ContainsKey('URI')) {
        if (-not $Symmetric -or $expRegMap['URI'].InnerText -notmatch '^\\[^\\]+$') { return 'RegistrationInfo' }
    } elseif ($actRegMap.ContainsKey('URI')) {
        $uriText = $actRegMap['URI'].InnerText
        if ($TaskName) {
            if ($uriText -cne "\$TaskName") { return 'RegistrationInfo' }
        } elseif ($uriText -notmatch '^\\[^\\]+$') {
            return 'RegistrationInfo'
        }
    }
    if ($expRegMap.ContainsKey('SecurityDescriptor') -and $actRegMap.ContainsKey('SecurityDescriptor')) {
        if ($expRegMap['SecurityDescriptor'].InnerText -cne $actRegMap['SecurityDescriptor'].InnerText) { return 'RegistrationInfo' }
    } elseif ($expRegMap.ContainsKey('SecurityDescriptor')) {
        if (-not $Symmetric -or -not [string]::IsNullOrWhiteSpace($expRegMap['SecurityDescriptor'].InnerText)) { return 'RegistrationInfo' }
    } elseif ($actRegMap.ContainsKey('SecurityDescriptor')) {
        if (-not [string]::IsNullOrWhiteSpace($actRegMap['SecurityDescriptor'].InnerText)) { return 'RegistrationInfo' }
    }
    $otherExpReg = @($expRegMap.Keys | Where-Object { $_ -notin @('URI', 'SecurityDescriptor') } | Sort-Object)
    $otherActReg = @($actRegMap.Keys | Where-Object { $_ -notin @('URI', 'SecurityDescriptor') } | Sort-Object)
    if ($otherExpReg.Count -ne $otherActReg.Count) { return 'RegistrationInfo' }
    for ($i = 0; $i -lt $otherExpReg.Count; $i++) {
        if ($otherExpReg[$i] -cne $otherActReg[$i]) { return 'RegistrationInfo' }
        if ((Get-CanonicalXmlString $expRegMap[$otherExpReg[$i]]) -cne (Get-CanonicalXmlString $actRegMap[$otherActReg[$i]])) { return 'RegistrationInfo' }
    }
    return $null
}

function Assert-TaskXmlEquivalent([string]$Name, [string]$ExpectedXml, [string]$ActualXml) {
    try { [xml]$expected = $ExpectedXml; [xml]$actual = $ActualXml }
    catch { throw "Task $Name returned invalid XML after registration." }
    $mismatch = Get-TaskXmlMismatch -Expected $expected -Actual $actual -TaskName $Name
    if ($null -ne $mismatch) {
        if ($mismatch -eq 'RegistrationInfo description') {
            throw "Task $Name did not retain its RegistrationInfo description."
        }
        throw "Task $Name did not retain its $mismatch definition."
    }
}
function Assert-ManagerTask([string]$Name, [string]$Xml) {
    if ([string]::IsNullOrWhiteSpace($Xml)) { return }
    $entry = $manifest.tasks.$Name
    $installedXml = if ($entry -is [System.Collections.IDictionary]) { $entry.installedXml } else { $entry.installedXml }
    if ($manifestWasExisting -and $null -ne $installedXml -and -not [string]::IsNullOrWhiteSpace($installedXml)) {
        if (-not (Test-TaskXmlSame $Xml $installedXml)) {
            throw "Refusing to replace task whose XML differs from the last verified installation: $Name"
        }
        return
    }
    if ($manifestWasExisting -and ($null -eq $installedXml -or [string]::IsNullOrWhiteSpace($installedXml))) {
        try { [xml]$doc = $Xml }
        catch { throw "Refusing to replace task with invalid XML and no installedXml in manifest: $Name" }
        $desc = $doc.SelectSingleNode("/*[local-name()='Task']/*[local-name()='RegistrationInfo']/*[local-name()='Description']")
        if ($null -eq $desc -or $desc.InnerText -ne 'OpenBot power manager v1') {
            throw "Refusing to replace task without installedXml and without OpenBot v1 signature: $Name"
        }
        return
    }
    throw "Refusing to replace task without a matching installed definition in the backup manifest: $Name"
}

function Assert-RollbackTaskOwnership([string]$Name, [string]$Xml, [string]$PlannedXml) {
    if ([string]::IsNullOrWhiteSpace($Xml)) { return }
    if (-not [string]::IsNullOrWhiteSpace($PlannedXml) -and (Test-TaskXmlSame $Xml $PlannedXml)) {
        return
    }
    Assert-ManagerTask $Name $Xml
}

function Register-TaskXml([string]$Name, [string]$Xml) {
    [void](Invoke-TaskCommand 'Register-ScheduledTask' @{ TaskName = $Name; Xml = $Xml; Force = $true; ErrorAction = 'Stop' })
    $actual = Get-ExistingTaskXml $Name
    if ($null -eq $actual) { throw "Task $Name is absent after Register-ScheduledTask reported success." }
    Assert-TaskXmlEquivalent $Name $Xml $actual
}

function Test-TaskXmlSame([string]$Left, [string]$Right) {
    if ([string]::IsNullOrWhiteSpace($Left) -or [string]::IsNullOrWhiteSpace($Right)) {
        return ([string]::IsNullOrWhiteSpace($Left) -and [string]::IsNullOrWhiteSpace($Right))
    }
    try {
        [xml]$leftDoc = $Left
        [xml]$rightDoc = $Right
        return ($null -eq (Get-TaskXmlMismatch -Expected $leftDoc -Actual $rightDoc -IgnoreOpenBotDue -Symmetric))
    } catch { return $false }
}

function Set-ManifestInstalledXml($ManifestObj, [string]$TaskName, [string]$Xml) {
    $entry = $ManifestObj.tasks.$TaskName
    if ($entry -is [System.Collections.IDictionary]) { $entry['installedXml'] = $Xml }
    else { $entry | Add-Member -NotePropertyName installedXml -NotePropertyValue $Xml -Force }
}

function Remove-ManifestInstalledXml($ManifestObj, [string]$TaskName) {
    $entry = $ManifestObj.tasks.$TaskName
    if ($entry -is [System.Collections.IDictionary]) {
        if ($entry.Contains('installedXml')) { $entry.Remove('installedXml') }
    } elseif ($null -ne $entry -and $null -ne $entry.PSObject.Properties['installedXml']) {
        $entry.PSObject.Properties.Remove('installedXml')
    }
}

function Write-BackupManifest($Manifest, [string]$Path) {
    $temporaryPath = "$Path.tmp"
    $Manifest | ConvertTo-Json -Depth 8 | Set-Content -Encoding UTF8 -LiteralPath $temporaryPath -ErrorAction Stop
    Move-Item -LiteralPath $temporaryPath -Destination $Path -Force -ErrorAction Stop
}

function Remove-Task([string]$Name) {
    if ($null -eq (Get-ExistingTaskXml $Name)) { return }
    [void](Invoke-TaskCommand 'Unregister-ScheduledTask' @{ TaskName = $Name; Confirm = $false; ErrorAction = 'Stop' })
    if ($null -ne (Get-ExistingTaskXml $Name)) {
        throw "Task $Name still exists after Unregister-ScheduledTask reported success."
    }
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
$manifest = $null
$manifestPath = Join-Path $BackupDirectory 'manifest.json'
if (Test-Path -LiteralPath $manifestPath) {
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    if ($manifest.state -eq 'restored') {
        $history = Join-Path $BackupDirectory ('history-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force -Path $history | Out-Null
        foreach ($file in @($manifestPath, (Join-Path $BackupDirectory 'OpenBotPowerManagerStartup.xml'), (Join-Path $BackupDirectory 'OpenBotPowerManagerWake.xml'))) {
            if (Test-Path -LiteralPath $file) { Move-Item -LiteralPath $file -Destination $history }
        }
        $manifest = $null
    }
}
$isFirstInstall = $false
if ($null -ne $manifest) {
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
    if (@(Get-ChildItem -LiteralPath $BackupDirectory -Force | Where-Object { $_.Name -notlike 'history-*' }).Count -gt 0) {
        throw 'Backup directory contains files but no manifest; refusing to overwrite a partial backup.'
    }
    foreach ($name in $taskNames) {
        if ($null -ne (Get-ExistingTaskXml $name)) {
            throw "Refusing first install over an existing OpenBot task: $name"
        }
    }
    $snapshot = [ordered]@{ version = 1; tasks = [ordered]@{} }
    foreach ($name in $taskNames) {
        $snapshot.tasks[$name] = @{ existed = $false }
    }
    $manifest = $snapshot
    $isFirstInstall = $true
}
$manifestWasExisting = -not $isFirstInstall

# Snapshot the current OpenBot task pair for rollback if either registration fails.
$before = @{}
foreach ($name in $taskNames) {
    $before[$name] = Get-ExistingTaskXml $name
    if ($manifestWasExisting -and $manifest.tasks.$name.existed -and $null -eq $before[$name]) {
        throw "Task $name is absent while its existing backup says it existed; refusing to reuse stale backup data."
    }
    Assert-ManagerTask $name $before[$name]
}
$stagedManifest = $manifest | ConvertTo-Json -Depth 8 | ConvertFrom-Json
$stagedManifestPath = "$manifestPath.staged.tmp"
$plannedDefinitions = @{}
$attempted = [System.Collections.Generic.List[string]]::new()
$changed = [System.Collections.Generic.List[string]]::new()
$monitorStarted = $false
try {
    foreach ($name in $taskNames) {
        $attempted.Add($name)
        $definition = Get-TaskDefinition $name $resolvedExe $currentUser
        $plannedDefinitions[$name] = $definition
        Set-ManifestInstalledXml $stagedManifest $name $definition
        Register-TaskXml $name $definition
        $changed.Add($name)
    }
    Write-BackupManifest $stagedManifest $stagedManifestPath
    [void](Invoke-TaskCommand 'Start-ScheduledTask' @{ TaskName = $startupName; ErrorAction = 'Stop' })
    $monitorStarted = $true
    Move-Item -LiteralPath $stagedManifestPath -Destination $manifestPath -Force -ErrorAction Stop
} catch {
    $installError = $_
    if (Test-Path -LiteralPath "$stagedManifestPath.tmp") { Remove-Item -LiteralPath "$stagedManifestPath.tmp" -Force -ErrorAction SilentlyContinue }
    if (Test-Path -LiteralPath $stagedManifestPath) { Remove-Item -LiteralPath $stagedManifestPath -Force -ErrorAction SilentlyContinue }
    if ($monitorStarted) {
        try { [void](Invoke-TaskCommand 'Stop-ScheduledTask' @{ TaskName = $startupName; ErrorAction = 'Stop' }) }
        catch { Write-Warning "Failed to stop monitor task during rollback: $($_.Exception.GetType().Name)" }
    }
    foreach ($name in $attempted) {
        if ($changed.Contains($name)) { continue }
        try {
            $after = Get-ExistingTaskXml $name
            if (-not (Test-TaskXmlSame $before[$name] $after)) { $changed.Add($name) }
        } catch { Write-Warning "Could not determine whether $name changed during rollback: $($_.Exception.GetType().Name)" }
    }
    foreach ($name in $changed) {
        try {
            $after = Get-ExistingTaskXml $name
            if ($null -eq $before[$name]) {
                if ($null -ne $after) {
                    Assert-RollbackTaskOwnership $name $after $plannedDefinitions[$name]
                    Remove-Task $name
                }
            } elseif (-not (Test-TaskXmlSame $before[$name] $after)) {
                if ($null -ne $after) { Assert-RollbackTaskOwnership $name $after $plannedDefinitions[$name] }
                Register-TaskXml $name $before[$name]
            }
        } catch { Write-Warning "Rollback of $name failed: $($_.Exception.GetType().Name)" }
    }
    try {
        $postRollback = @{}
        $queryFailed = $false
        foreach ($name in $taskNames) {
            try { $postRollback[$name] = Get-ExistingTaskXml $name }
            catch { $queryFailed = $true; Write-Warning "Could not inspect $name after rollback: $($_.Exception.GetType().Name)" }
        }
        if (-not $queryFailed) {
            $rollbackComplete = $true
            foreach ($name in $taskNames) {
                if (-not (Test-TaskXmlSame $before[$name] $postRollback[$name])) {
                    $rollbackComplete = $false
                    break
                }
            }
            if ($rollbackComplete) {
                if ($isFirstInstall -and (Test-Path -LiteralPath $manifestPath)) {
                    Remove-Item -LiteralPath $manifestPath -Force -ErrorAction SilentlyContinue
                }
            } else {
                $reconciledManifest = $manifest | ConvertTo-Json -Depth 8 | ConvertFrom-Json
                foreach ($name in $taskNames) {
                    $currentXml = $postRollback[$name]
                    if ($null -eq $currentXml) {
                        Remove-ManifestInstalledXml $reconciledManifest $name
                    } elseif (($null -ne $before[$name]) -and (Test-TaskXmlSame $before[$name] $currentXml)) {
                        # Keep original installedXml from $manifest.
                    } elseif ($plannedDefinitions.ContainsKey($name) -and (Test-TaskXmlSame $currentXml $plannedDefinitions[$name])) {
                        Set-ManifestInstalledXml $reconciledManifest $name $plannedDefinitions[$name]
                    } else {
                        Remove-ManifestInstalledXml $reconciledManifest $name
                    }
                }
                Write-BackupManifest $reconciledManifest $manifestPath
            }
        }
    } catch { Write-Warning "Failed to reconcile backup manifest during rollback: $($_.Exception.GetType().Name)" }
    throw $installError
}

Write-Output "Installed $startupName and $wakeName from $resolvedExe. Backups: $BackupDirectory"
