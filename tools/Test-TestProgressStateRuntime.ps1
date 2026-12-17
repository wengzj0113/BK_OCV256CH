param(
    [string]$AssemblyPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'bin\AnyCPU\XL_OCV_256CH.exe')
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $AssemblyPath)) { throw "Assembly not found: $AssemblyPath" }

$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$stateType = $assembly.GetType('software.TestProgressState', $true)
$state = [Activator]::CreateInstance($stateType)
$state.Reset('Waiting')
$snapshot = $state.CreateSnapshot()
if ($snapshot.Stage.ToString() -ne 'Idle') { throw 'Reset did not restore Idle stage.' }
if ($snapshot.ProgressPercent -ne 0) { throw 'Reset did not clear progress.' }
if ($null -ne $snapshot.EstimatedRemaining) { throw 'Idle state must not show an ETA.' }

$state.Begin(256, 'Preparing')
Start-Sleep -Milliseconds 400
$snapshot = $state.CreateSnapshot()
if ($snapshot.ProgressPercent -ne 0 -or $snapshot.Elapsed -ne [TimeSpan]::Zero) { throw 'Preparation must not start the acquisition clock.' }
if ($null -ne $snapshot.EstimatedRemaining) { throw 'Preparation must not show an acquisition ETA.' }

$state.StartAcquisition('Acquiring')
$snapshot = $state.CreateSnapshot()
if ($snapshot.Stage.ToString() -ne 'Testing' -or $snapshot.CompletedCount -ne 0) { throw 'Acquisition must begin without counting any results.' }
if ($null -eq $snapshot.EstimatedRemaining -or
    [Math]::Abs(($snapshot.Elapsed + $snapshot.EstimatedRemaining).TotalSeconds - 89.6) -gt 0.01) {
    throw 'A 256-channel acquisition must estimate 89.6 seconds.'
}
$state.ReceiveResults(256)
$snapshot = $state.CreateSnapshot()
if ($snapshot.ProgressPercent -ne 100 -or $snapshot.CompletedCount -ne 256) { throw 'A validated batch must immediately complete the channel progress.' }

$state.BeginAutomaticRetest(1, 2, 'Preparing retest')
$snapshot = $state.CreateSnapshot()
if ($snapshot.ProgressPercent -ne 0 -or $snapshot.CompletedCount -ne 0 -or $snapshot.TotalCount -ne 1) { throw 'Each retest must start with a fresh channel count.' }
$state.StartAcquisition('Retesting')
Start-Sleep -Milliseconds 450
$snapshot = $state.CreateSnapshot()
if ($snapshot.ProgressPercent -ne 99 -or $snapshot.CompletedCount -ne 0) { throw 'Estimated time must stop at 99% without inventing received channels.' }
if ($null -eq $snapshot.EstimatedRemaining -or $snapshot.EstimatedRemaining.TotalSeconds -ne 0) {
    throw 'A one-channel estimate must expire after 0.35 seconds.'
}

$state.ReceiveResults(1)
$snapshot = $state.CreateSnapshot()
if ($snapshot.ProgressPercent -ne 100 -or $snapshot.CompletedCount -ne 1 -or [string]::IsNullOrEmpty($snapshot.RetestTitle)) {
    throw 'A received retest batch must show 100% while retaining its round title.'
}
$state.Complete('Completed')
$snapshot = $state.CreateSnapshot()
if ($snapshot.Stage.ToString() -ne 'Completed' -or $snapshot.ProgressPercent -ne 100) { throw 'Complete did not finalize progress.' }
if ($null -ne $snapshot.EstimatedRemaining) { throw 'Completed progress must not retain an ETA.' }

foreach ($terminalStage in @('Fail', 'Cancel')) {
    $state = [Activator]::CreateInstance($stateType)
    $state.Begin(10, 'Preparing')
    $state.StartAcquisition('Acquiring')
    if ($terminalStage -eq 'Fail') { $state.Fail('Failed') } else { $state.Cancel('Canceled') }
    $snapshot = $state.CreateSnapshot()
    $terminalPercent = $snapshot.ProgressPercent
    $terminalElapsed = $snapshot.Elapsed.TotalSeconds
    if ($terminalPercent -ge 100 -or $snapshot.CompletedCount -ne 0) { throw "$terminalStage must not fabricate results." }
    if ($null -ne $snapshot.EstimatedRemaining) { throw "$terminalStage state must not show an ETA." }
    Start-Sleep -Milliseconds 150
    $laterSnapshot = $state.CreateSnapshot()
    if ($laterSnapshot.ProgressPercent -ne $terminalPercent) { throw "$terminalStage progress continued after termination." }
    if ([Math]::Abs($laterSnapshot.Elapsed.TotalSeconds - $terminalElapsed) -gt 0.1) { throw "$terminalStage elapsed time continued after termination." }
}

Write-Output 'Test progress state runtime: PASS'
