param(
    [Parameter(Mandatory)][guid]$RequestId,
    [Parameter(Mandatory)][ValidateSet('test-signing', 'test-approval', 'release-signing')][string]$Policy,
    [Parameter(Mandatory)][ValidateSet('manager-binaries', 'manager-setup')][string]$Configuration
)

$ErrorActionPreference = 'Stop'
$needsApproval = $Policy -ne 'test-signing'
if ($needsApproval -and -not $env:SIGNPATH_APPROVER_TOKEN) {
    throw 'Missing SignPath approver token from the protected signpath-release environment.'
}

# Only operate on the ID returned by the preceding GitHub connector step.
$url = "https://app.signpath.io/API/v1/3c642f04-b870-4be8-8261-467eb96885a8/SigningRequests/$RequestId"
$submitter = @{ Authorization = "Bearer $env:SIGNPATH_API_TOKEN" }
$deadline = [DateTime]::UtcNow.AddMinutes(30)
$approved = $false
while ($true) {
    $state = Invoke-RestMethod -Uri "$url/Status" -Headers $submitter -TimeoutSec 60 -MaximumRetryCount 3
    Write-Host "$Configuration request $RequestId - $($state.status) ($($state.workflowStatus))"
    if ($state.status -eq 'Completed') { break }
    if ($state.isFinalStatus -or $state.status -in 'Failed', 'Denied', 'Canceled') {
        throw "SignPath failed for $Configuration - $($state.workflowStatus)"
    }
    if ([DateTime]::UtcNow -ge $deadline) { throw "Timed out waiting for SignPath request $RequestId" }
    if (-not $approved -and 'WaitingForApproval' -in $state.status, $state.workflowStatus) {
        if (-not $needsApproval) { throw 'Unexpected approval request for automatic test signing.' }
        $approver = @{ Authorization = "Bearer $env:SIGNPATH_APPROVER_TOKEN" }
        Invoke-RestMethod -Method Post -Uri "$url/Approve" -Headers $approver -ContentType 'application/json' -Body '{}' -TimeoutSec 60 | Out-Null
        $approved = $true
        Write-Host "Sent GitHub approval to SignPath for $Configuration ($RequestId)"
    }
    Start-Sleep -Seconds 5
}

$archive = Join-Path $env:RUNNER_TEMP "signed-$Configuration.zip"
Invoke-WebRequest -Uri "$url/SignedArtifact" -Headers $submitter -OutFile $archive -TimeoutSec 300 -MaximumRetryCount 3
Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $env:RUNNER_TEMP "signed-$Configuration")
