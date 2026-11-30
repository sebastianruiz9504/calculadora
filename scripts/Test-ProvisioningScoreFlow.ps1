#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidatePath,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [string]$FixtureFilter='*.json'
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ProvisioningScoreContract.ps1')
$candidate=Get-Content -LiteralPath $CandidatePath -Raw | ConvertFrom-Json -AsHashtable -DateKind String
$actions=$candidate.definition.actions
$testActions=[ordered]@{}
$testActions.varFechaISO=Copy-ScoreJson $actions.varFechaISO
$testActions.varFechaISO.runAfter=@{}
$testActions.Create_HTML_table=Copy-ScoreJson $actions.Create_HTML_table
$testActions.Create_HTML_table.runAfter=@{varFechaISO=@('Succeeded')}
$testActions.ResumenAngie=Copy-ScoreJson $actions.ResumenAngie
$testActions.DetallePuntajes=Copy-ScoreJson $actions.DetallePuntajes
$persist=$actions.Condition.actions.Add_a_new_row_1.inputs.parameters
$testActions.Response=@{
    type='Response';kind='Http';runAfter=@{DetallePuntajes=@('Succeeded')}
    inputs=@{statusCode=200;body=@{
        description=$persist.'item/cr07a_aprovisionamientodetallelargo'
        score=$persist.'item/cr07a_score'
        commission=$persist.'item/cr07a_commission'
        contractValue=$persist.'item/cr07a_contractvalue'
    }}
}
if (@($testActions.Values | Where-Object type -notin @('InitializeVariable','Table','Compose','Response')).Count) { throw 'Unexpected action in isolated test flow.' }
$definition=@{
    '$schema'='https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#'
    contentVersion='1.0.0.0';triggers=@{manual=(Copy-ScoreJson $candidate.definition.triggers.manual)};actions=$testActions
}
$testName='Codex Score Precision Test '+[guid]::NewGuid().ToString('N')
New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
$token=az account get-access-token --subscription 7018b9b6-5dfc-4d91-bc4d-5f29f27553bd --resource https://service.flow.microsoft.com/ --query accessToken -o tsv
if ($LASTEXITCODE -or !$token) { throw 'Existing Flow authentication unavailable.' }
$headers=@{Authorization='Bearer '+$token}
$base='https://api.flow.microsoft.com/providers/Microsoft.ProcessSimple/environments/Default-cab7ea42-4a21-4548-952f-fcde81f2bdd6'
$testId=$null
$results=[System.Collections.Generic.List[object]]::new()
try {
    $created=Invoke-RestMethod -Method Post -Uri "$base/flows?api-version=2016-11-01" -Headers $headers -ContentType 'application/json' -Body (@{properties=@{displayName=$testName;state='Started';definition=$definition;connectionReferences=@{}}} | ConvertTo-Json -Depth 100 -Compress) -MaximumRetryCount 0
    $testId=$created.name
    if (!$testId) { throw 'Test flow creation response omitted its identity. Reconcile by the unique test name before retrying.' }
    @{Id=$testId;Name=$testName;ProductionFlowUntouched=$true;Actions=@($testActions.Keys)} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'test-flow.json') -Encoding utf8NoBOM
    Write-Output "Isolated test flow created: $testId"
    $callback=Invoke-RestMethod -Method Post -Uri "$base/flows/$testId/triggers/manual/listCallbackUrl?api-version=2016-11-01" -Headers $headers -ContentType 'application/json' -Body '{}' -MaximumRetryCount 0
    $callbackUri=if ($callback.response.value) { [string]$callback.response.value } else { [string]$callback.value }
    if (!$callbackUri -or ([uri]$callbackUri).Scheme -ne 'https') { throw 'No HTTPS callback URL returned.' }
    foreach ($file in Get-ChildItem -LiteralPath $FixtureDirectory -Filter $FixtureFilter | Sort-Object Name) {
        $fixture=Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable -DateKind String
        if (!$fixture.Contains('payload') -or !$fixture.payload.lineItems) { throw "Invalid test fixture: $($file.Name). Expected lowercase payload with lineItems." }
        $actual=Invoke-RestMethod -Method Post -Uri $callbackUri -ContentType 'application/json' -Body ($fixture.payload | ConvertTo-Json -Depth 100 -Compress) -TimeoutSec 60 -MaximumRetryCount 0
        $actual | ConvertTo-Json -Depth 60 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory ($file.BaseName+'.response.json')) -Encoding utf8NoBOM
        $snapshot=[string]$actual.description
        $start=$snapshot.LastIndexOf('Líneas:',[StringComparison]::Ordinal)
        $end=$snapshot.LastIndexOf('BusinessId:',[StringComparison]::Ordinal)
        if ($start -lt 0 -or $end -le $start) { throw "Missing structured score snapshot for $($file.Name)." }
        $lines=$snapshot.Substring($start+'Líneas:'.Length,$end-$start-'Líneas:'.Length).Trim() | ConvertFrom-Json -AsHashtable -DateKind String
        $expectedLines=$fixture.payload.lineItemsJson | ConvertFrom-Json -AsHashtable -DateKind String
        if ((Get-ScoreJsonHash $lines) -ne (Get-ScoreJsonHash $expectedLines)) { throw "Line snapshot mismatch for $($file.Name)." }
        if ($fixture.expected -and !$fixture.legacy) {
            if ([decimal]$actual.score -ne [decimal]$fixture.expected.points -or [decimal]$actual.commission -ne [decimal]$fixture.expected.commission -or [decimal]$actual.contractValue -ne [decimal]$fixture.expected.totalSale) { throw "Decimal result mismatch for $($file.Name)." }
        }
        $results.Add(@{Case=$file.BaseName;Passed=$true;Lines=@($lines).Count;Legacy=([bool]$fixture.legacy)})
        Write-Output "Passed live flow expression and schema: $($file.BaseName)"
    }
} catch {
    if ($testId) {
        $recent=Invoke-RestMethod -Uri "$base/flows/$testId/runs?api-version=2016-11-01&`$top=1" -Headers $headers
        $failedRun=@($recent.value)[0]
        if ($failedRun) {
            $runActions=Invoke-RestMethod -Uri "$base/flows/$testId/runs/$($failedRun.name)/actions?api-version=2016-11-01" -Headers $headers
            $failures=@($runActions.value | ForEach-Object { @{Name=$_.name;Status=$_.properties.status;Error=$_.properties.error} })
            @{Run=$failedRun.properties.status;Error=$failedRun.properties.error;Actions=$failures} | ConvertTo-Json -Depth 15 | Tee-Object -FilePath (Join-Path $EvidenceDirectory 'failure.json') | Write-Output
        }
    }
    throw
} finally {
    if ($testId) {
        Invoke-RestMethod -Method Delete -Uri "$base/flows/$($testId)?api-version=2016-11-01" -Headers $headers -MaximumRetryCount 0 | Out-Null
        @{Id=$testId;Deleted=$true} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'test-flow-cleanup.json') -Encoding utf8NoBOM
    }
    $token=$null; $headers=$null
}
@{Passed=$true;Cases=$results;NoNotifications=$true;NoBusinessWrites=$true;TestFlowDeleted=$true} | ConvertTo-Json -Depth 12 | Tee-Object -FilePath (Join-Path $EvidenceDirectory 'result.json')
