#Requires -Version 5.1
[CmdletBinding(DefaultParameterSetName = 'Assembly')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'Assembly')][string]$CoreAssemblyPath,
    [Parameter(Mandatory = $true, ParameterSetName = 'Script')][string]$ExportScriptPath
)

$ErrorActionPreference = 'Stop'
$testDirectory = Join-Path ([IO.Path]::GetTempPath()) ('RemoteAppManager-ExportTest-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testDirectory | Out-Null

try {
    if ($PSCmdlet.ParameterSetName -eq 'Assembly') {
        # Read the .NET 10 assembly in pwsh, then exercise its script in the production engine.
        $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $CoreAssemblyPath))
        $brokerType = $assembly.GetType('RemoteAppManager.Core.Services.RdsBrokerService', $true)
        $exportText = $brokerType.GetField('ExportScriptContent', [Reflection.BindingFlags]'NonPublic,Static').GetRawConstantValue()
        $scriptFile = Join-Path $testDirectory 'rd_export.ps1'
        [IO.File]::WriteAllText($scriptFile, $exportText, [Text.UTF8Encoding]::new($true))
        $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        & $windowsPowerShell -NoProfile -NonInteractive -File $PSCommandPath -ExportScriptPath $scriptFile
        if ($LASTEXITCODE -ne 0) { throw "Windows PowerShell export test failed (exit code $LASTEXITCODE)" }
        return
    }

    $exportScript = [scriptblock]::Create([IO.File]::ReadAllText($ExportScriptPath))
    # All RDS commands are replaced locally; this test never contacts a broker.
    function Import-Module { param($Name, $ErrorAction) }
    function Get-RDConnectionBrokerHighAvailability { param($ConnectionBroker, $ErrorAction) return $null }
    function Get-RDSessionCollection {
        param($ConnectionBroker)
        [pscustomobject]@{ CollectionName = 'Business'; CollectionAlias = 'BUSINESS'; ResourceType = $script:resourceType }
    }
    function Get-RDSessionHost {
        param($CollectionName, $ConnectionBroker)
        [pscustomobject]@{ SessionHost = 'host.example.invalid'; NewConnectionAllowed = 'Yes' }
    }
    function Get-RDUserSession {
        param($ConnectionBroker, $ErrorAction)
        if ($script:failSessions) { throw 'Simulated broker session error' }
        [pscustomobject]@{
            HostServer = 'host.example.invalid'; UserName = 'test-user'; DomainName = 'EXAMPLE'
            UnifiedSessionId = 7; SessionState = 'STATE_ACTIVE'
        }
    }
    function Get-RDRemoteApp {
        param($CollectionName, $ConnectionBroker, $ErrorAction)
        if ($script:failApps) { throw 'Simulated RemoteApp read failure' }
        if ($script:emptyApps) { return }
        [pscustomobject]@{
            Alias = 'accounting'; DisplayName = 'Accounting'; FilePath = 'C:\Apps\accounting.exe'
            RequiredCommandLine = '/base "Business"'; ShowInWebAccess = $true
            UserGroups = @('EXAMPLE\Accounting')
        }
    }

    foreach ($script:resourceType in @(0, 1, $null)) {
        $script:failApps = $false
        $script:emptyApps = $false
        $outFile = Join-Path $testDirectory 'result.json'
        & $exportScript -OutFile $outFile
        $result = Get-Content -LiteralPath $outFile -Raw | ConvertFrom-Json
        if (@($result.Sessions).Count -ne 1 -or $result.Sessions[0].SessionId -ne 7 -or
            $result.Sessions[0].State -ne 'STATE_ACTIVE') {
            throw 'Broker sessions lost during export'
        }
        if (@($result.Apps).Count -ne 1 -or $result.Apps[0].Alias -ne 'accounting' -or
            $result.Apps[0].Collection -ne 'Business' -or
            $result.Apps[0].RequiredCommandLine -ne '/base "Business"' -or
            @($result.Apps[0].UserGroups)[0] -ne 'EXAMPLE\Accounting') {
            throw "Published application missing or corrupted for ResourceType='$script:resourceType'"
        }
    }

    $script:resourceType = 0
    $script:emptyApps = $true
    $script:failSessions = $true
    & $exportScript -OutFile $outFile
    $result = Get-Content -LiteralPath $outFile -Raw | ConvertFrom-Json
    if (@($result.Pools).Count -ne 1 -or @($result.Apps).Count -ne 0 -or @($result.Sessions).Count -ne 0) {
        throw 'A genuinely empty collection must remain valid'
    }

    $script:failApps = $true
    & $exportScript -OutFile $outFile
    $failure = Get-Content -LiteralPath $outFile -Raw
    if ($failure -notlike 'ERROR:*RemoteApp not read:*Simulated RemoteApp read failure*') {
        throw 'RemoteApp read failure was reported as a successful empty export'
    }
    Write-Output "PASS (PowerShell $($PSVersionTable.PSVersion)): ResourceType 0/1/null, application fields, empty collection and read failure"
}
finally {
    # Only exact files created by this test are removed, without recursive deletion.
    foreach ($name in @('result.json', 'result.json.tmp', 'rd_export.ps1')) {
        $path = Join-Path $testDirectory $name
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue }
    }
    Remove-Item -LiteralPath $testDirectory -ErrorAction SilentlyContinue
}
