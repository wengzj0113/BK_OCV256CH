param([string]$Server = '(localdb)\XL-OCV-KSummary-Verify')
$ErrorActionPreference = 'Stop'
if ($Server -notmatch '^\(localdb\)\\XL-OCV-KSummary-(Verify|Modern)$') {
    throw 'This fixture only supports the dedicated disposable summary verification instances.'
}
Add-Type -AssemblyName System.Data
$connectionString = "Data Source=$Server;Initial Catalog=OCV_DATA;Integrated Security=True;Connect Timeout=10"
$code = 'SUMMARY-CONCURRENT-' + [guid]::NewGuid().ToString('N')
$first = New-Object System.Data.SqlClient.SqlConnection($connectionString)
$second = New-Object System.Data.SqlClient.SqlConnection($connectionString)
try {
    $first.Open()
    $second.Open()
    $setup = $first.CreateCommand()
    $setup.CommandText = @"
INSERT dbo.Tray(TrayCode,SourceType) VALUES(N'$code',N'Verification');
DECLARE @trayId bigint=SCOPE_IDENTITY();
INSERT dbo.TestTask(TaskCode,TrayId,TrayCode,OcvStageId,TestType,ChannelCount)
SELECT N'$code-'+StageCode,@trayId,N'$code',OcvStageId,N'Formal',1
FROM dbo.OcvStage WHERE StageCode IN(N'OCV0',N'OCV1');
"@
    [void]$setup.ExecuteNonQuery()
    $save0 = $first.CreateCommand()
    $save0.CommandText = @"
BEGIN TRANSACTION;
DECLARE @id bigint; SELECT @id=TestTaskId FROM dbo.TestTask WHERE TaskCode=N'$code-OCV0';
DECLARE @results dbo.TestResultInputType;
INSERT @results(ChannelNo,BatteryCode,VoltageVolt,FinalResistanceMilliohm,IsNg,ResultSource)
VALUES(1,N'$code',3.500000000,1,0,N'FormalTest');
EXEC dbo.usp_SaveTestResults @TestTaskId=@id,@StageTestTime='2026-10-21T08:00:00',@Results=@results;
"@
    [void]$save0.ExecuteNonQuery()
    $save1 = $second.CreateCommand()
    $save1.CommandTimeout = 20
    $save1.CommandText = @"
DECLARE @id bigint; SELECT @id=TestTaskId FROM dbo.TestTask WHERE TaskCode=N'$code-OCV1';
DECLARE @results dbo.TestResultInputType;
INSERT @results(ChannelNo,BatteryCode,VoltageVolt,FinalResistanceMilliohm,IsNg,ResultSource)
VALUES(1,N'$code',3.510000000,1.1,0,N'FormalTest');
EXEC dbo.usp_SaveTestResults @TestTaskId=@id,@StageTestTime='2026-10-21T10:00:00',@Results=@results;
"@
    $pending = $save1.ExecuteNonQueryAsync()
    [System.Threading.Tasks.Task]::Delay(200).Wait()
    if ($pending.IsCompleted) { throw 'Concurrent save did not wait for the current result transaction.' }
    $commit = $first.CreateCommand()
    $commit.CommandText = 'COMMIT TRANSACTION;'
    [void]$commit.ExecuteNonQuery()
    [void]$pending.GetAwaiter().GetResult()
    $check = $first.CreateCommand()
    $check.CommandText = @"
SELECT COUNT(*) FROM dbo.CellOcvSummary
WHERE BatteryCode=N'$code' AND Vol0=3.500000000 AND Vol1=3.510000000
AND Res0=1 AND Res1=1.1 AND K1=0.005000000 AND K2 IS NULL;
"@
    if ([int]$check.ExecuteScalar() -ne 1) { throw 'Concurrent stages were lost or the K value is incorrect.' }
    Write-Output 'PASS: concurrent saves serialize and preserve both stages in one summary row.'
}
finally {
    if ($null -ne $save1 -and $null -ne $pending -and -not $pending.IsCompleted) { $save1.Cancel() }
    if ($first.State -eq 'Open') {
        $rollback = $first.CreateCommand()
        $rollback.CommandText = 'IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;'
        [void]$rollback.ExecuteNonQuery()
    }
    $first.Dispose()
    $second.Dispose()
    $cleanup = New-Object System.Data.SqlClient.SqlConnection($connectionString)
    try {
        $cleanup.Open()
        $command = $cleanup.CreateCommand()
        $command.CommandText = @"
BEGIN TRANSACTION;
DELETE dbo.CellOcvSummary WHERE BatteryCode=N'$code';
DELETE dbo.TestResult WHERE BatteryCode=N'$code';
DELETE dbo.TestTask WHERE TrayCode=N'$code';
DELETE dbo.Tray WHERE TrayCode=N'$code';
COMMIT TRANSACTION;
"@
        [void]$command.ExecuteNonQuery()
    }
    finally { $cleanup.Dispose() }
}
