#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [switch]$Apply,
    [string]$ExpectedSnapshotSha256 = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ProvisioningScoreContract.ps1')
$flowUri = 'https://api.flow.microsoft.com/providers/Microsoft.ProcessSimple/environments/Default-cab7ea42-4a21-4548-952f-fcde81f2bdd6/flows/cd832a5e-56e4-41b2-adf5-e2d130a5d468?api-version=2016-11-01'
if ($Apply -and $ExpectedSnapshotSha256 -notmatch '^[a-fA-F0-9]{64}$') { throw 'Apply requires a fresh expected snapshot hash.' }
New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
$token = az account get-access-token --subscription 7018b9b6-5dfc-4d91-bc4d-5f29f27553bd --resource https://service.flow.microsoft.com/ --query accessToken -o tsv
if ($LASTEXITCODE -or !$token) { throw 'Existing Flow authentication is unavailable.' }
$headers = @{Authorization='Bearer '+$token}
$response = Invoke-WebRequest -Uri $flowUri -Headers $headers
$flow = ConvertFrom-Json -InputObject $response.Content -AsHashtable -DateKind String
$before = Get-ScoreEditableFlow $flow
$snapshotHash = Get-ScoreJsonHash $before
$candidate = New-ProvisioningScoreContract $flow
$candidateHash = Get-ScoreJsonHash $candidate
$flow | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'flow-before.json') -Encoding utf8NoBOM
$candidate | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'flow-candidate.json') -Encoding utf8NoBOM
$result = [ordered]@{SnapshotSha256=$snapshotHash;CandidateSha256=$candidateHash;AlreadyConfigured=($snapshotHash -eq $candidateHash);Applied=$false}
if ($Apply -and $snapshotHash -ne $candidateHash) {
    if ($snapshotHash -ne $ExpectedSnapshotSha256) { throw 'Concurrent flow change detected; no update was made.' }
    $patchHeaders = @{Authorization=$headers.Authorization}
    if ($response.Headers.ETag) { $patchHeaders['If-Match'] = [string]$response.Headers.ETag }
    # No retry of mutations. Existing waiting approvals keep their own run definition.
    Invoke-RestMethod -Method Patch -Uri $flowUri -Headers $patchHeaders -ContentType 'application/json' -Body (@{properties=$candidate} | ConvertTo-Json -Depth 100 -Compress) -MaximumRetryCount 0 | Out-Null
    $after = Invoke-RestMethod -Uri $flowUri -Headers $headers
    $after = Copy-ScoreJson $after
    if ((Get-ScoreJsonHash (Get-ScoreEditableFlow $after)) -ne $candidateHash) { throw 'The published flow did not match the candidate; reconcile before retrying.' }
    $after | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'flow-after.json') -Encoding utf8NoBOM
    $result.Applied=$true
}
$result | ConvertTo-Json | Tee-Object -FilePath (Join-Path $EvidenceDirectory 'flow-result.json')
$token=$null; $headers=$null
