/*
  Cell OCV summary verification for a disposable OCV_DATA database.
  Run after 018_cell_ocv_summary.sql, or after the modern 001/002 scripts.
  All fixture writes are rolled back.
*/
USE OCV_DATA;
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.CellOcvSummary', N'U') IS NULL
BEGIN
    RAISERROR(N'dbo.CellOcvSummary is missing.', 16, 1);
    RETURN;
END
IF OBJECT_ID(N'dbo.usp_GetCellOcvSummary', N'P') IS NULL
BEGIN
    RAISERROR(N'dbo.usp_GetCellOcvSummary is missing.', 16, 1);
    RETURN;
END

IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.CellOcvSummary') AND name IN (N'TaskId0',N'TaskId1',N'TaskId2'))
    RAISERROR(N'Summary must not contain stage task ID fields.',16,1);
IF NOT EXISTS (SELECT 1 FROM sys.indexes i INNER JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
    INNER JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
    WHERE i.object_id=OBJECT_ID(N'dbo.CellOcvSummary') AND i.is_primary_key=1 AND c.name=N'BatteryCode')
    RAISERROR(N'BatteryCode must be the summary primary key.',16,1);

BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @suffix nvarchar(32) = REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N'');
    DECLARE @tray nvarchar(100) = N'CELL-OCV-VERIFY-' + @suffix;
    DECLARE @cell nvarchar(100) = N'CELL-OCV-CELL-' + @suffix;
    DECLARE @ngCell nvarchar(100) = N'CELL-OCV-NG-' + @suffix;
    DECLARE @auditCell nvarchar(100) = N'CELL-OCV-AUDIT-' + @suffix;
    DECLARE @taskCode nvarchar(100);
    DECLARE @taskId bigint;
    DECLARE @results dbo.TestResultInputType;

    SET @taskCode = @tray + N'-OCV0';
    EXEC dbo.usp_CreateTestTask @TaskCode=@taskCode, @TrayCode=@tray, @OcvStageCode=N'OCV0',
        @TestType=N'Formal', @ChannelCount=1, @OperatorName=N'Verification';
    SELECT @taskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@taskCode;
    INSERT @results(ChannelNo, BatteryCode, ExecutionOrder, VoltageVolt, RawResistanceMilliohm,
        CalibrationValueMilliohm, FinalResistanceMilliohm, IsNg, ResultSource)
    VALUES (1, @cell, 1, 3.500000000, 1.000000, 0, 1.000000, 0, N'FormalTest');
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId, @StageTestTime='2026-10-21T08:00:00.000', @Results=@results;
    DELETE @results;

    SET @taskCode = @tray + N'-OCV1';
    EXEC dbo.usp_CreateTestTask @TaskCode=@taskCode, @TrayCode=@tray, @OcvStageCode=N'OCV1',
        @TestType=N'Formal', @ChannelCount=1, @OperatorName=N'Verification';
    SELECT @taskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@taskCode;
    INSERT @results(ChannelNo, BatteryCode, ExecutionOrder, VoltageVolt, RawResistanceMilliohm,
        CalibrationValueMilliohm, FinalResistanceMilliohm, IsNg, ResultSource)
    VALUES (1, @cell, 1, 3.510000000, 1.100000, 0, 1.100000, 0, N'FormalTest');
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId, @StageTestTime='2026-10-21T10:00:00.000', @Results=@results;
    DELETE @results;

    SET @taskCode = @tray + N'-OCV2';
    EXEC dbo.usp_CreateTestTask @TaskCode=@taskCode, @TrayCode=@tray, @OcvStageCode=N'OCV2',
        @TestType=N'Formal', @ChannelCount=1, @OperatorName=N'Verification';
    SELECT @taskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@taskCode;
    INSERT @results(ChannelNo, BatteryCode, ExecutionOrder, VoltageVolt, RawResistanceMilliohm,
        CalibrationValueMilliohm, FinalResistanceMilliohm, IsNg, ResultSource)
    VALUES (1, @cell, 1, 3.530000000, 1.200000, 0, 1.200000, 0, N'FormalTest');
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId, @StageTestTime='2026-10-21T14:00:00.000', @Results=@results;
    DELETE @results;

    IF NOT EXISTS
    (
        SELECT 1 FROM dbo.CellOcvSummary
        WHERE BatteryCode=@cell AND Vol0=3.500000000 AND Vol1=3.510000000 AND Vol2=3.530000000
          AND Res0=1.000000 AND Res1=1.100000 AND Res2=1.200000
          AND Time0='2026-10-21T08:00:00.000' AND Time1='2026-10-21T10:00:00.000'
          AND Time2='2026-10-21T14:00:00.000' AND K1=0.005000000 AND K2=0.005000000
    )
        RAISERROR(N'OCV0/1/2 summary values or K1/K2 calculation are incorrect.', 16, 1);

    DECLARE @summary TABLE
    (
        BatteryCode nvarchar(100), Vol0 decimal(18,9), Vol1 decimal(18,9), Vol2 decimal(18,9),
        Res0 decimal(18,6), Res1 decimal(18,6), Res2 decimal(18,6),
        Time0 datetime2(3), Time1 datetime2(3), Time2 datetime2(3),
        K1 decimal(18,9), K2 decimal(18,9), TrayCode nvarchar(100), ChannelNo smallint,
        CreatedAt datetime2(0), UpdatedAt datetime2(3), RowVersion binary(8)
    );
    INSERT @summary EXEC dbo.usp_GetCellOcvSummary @BatteryCode=@cell;
    IF (SELECT COUNT(*) FROM @summary) <> 1
        RAISERROR(N'Summary lookup did not return exactly one row.', 16, 1);

    -- Replacing OCV0 must refresh K1 without discarding OCV1/2 or leaving K2 stale.
    SET @taskCode = @tray + N'-OCV0-REPEAT';
    EXEC dbo.usp_CreateTestTask @TaskCode=@taskCode, @TrayCode=@tray, @OcvStageCode=N'OCV0',
        @TestType=N'Formal', @ChannelCount=1, @OperatorName=N'Verification';
    SELECT @taskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@taskCode;
    INSERT @results(ChannelNo, BatteryCode, ExecutionOrder, VoltageVolt, RawResistanceMilliohm,
        CalibrationValueMilliohm, FinalResistanceMilliohm, IsNg, ResultSource)
    VALUES (1, @cell, 1, 3.490000000, 0.900000, 0, 0.900000, 0, N'FormalTest');
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId, @StageTestTime='2026-10-21T06:00:00.000', @Results=@results;
    IF NOT EXISTS (SELECT 1 FROM dbo.CellOcvSummary WHERE BatteryCode=@cell AND Vol0=3.490000000 AND K1=0.005000000 AND K2=0.005000000)
        RAISERROR(N'Replacing OCV0 did not recompute both adjacent K values.', 16, 1);

    -- Non-positive elapsed time must produce NULL rather than an invalid rate.
    SET @taskCode = @tray + N'-OCV1-REPEAT';
    EXEC dbo.usp_CreateTestTask @TaskCode=@taskCode, @TrayCode=@tray, @OcvStageCode=N'OCV1',
        @TestType=N'Formal', @ChannelCount=1, @OperatorName=N'Verification';
    SELECT @taskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@taskCode;
    DELETE @results;
    INSERT @results(ChannelNo, BatteryCode, ExecutionOrder, VoltageVolt, RawResistanceMilliohm,
        CalibrationValueMilliohm, FinalResistanceMilliohm, IsNg, ResultSource)
    VALUES (1, @cell, 1, 3.515000000, 1.150000, 0, 1.150000, 0, N'FormalTest');
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId, @StageTestTime='2026-10-21T05:00:00.000', @Results=@results;
    IF NOT EXISTS (SELECT 1 FROM dbo.CellOcvSummary WHERE BatteryCode=@cell AND K1 IS NULL AND K2=0.001666667)
        RAISERROR(N'A non-positive interval was not represented as NULL K1.', 16, 1);

    -- Prepare NG source rows through the normal save path before exercising retest.
    SET @taskCode = @tray + N'-OCV0-NG-FIXTURE';
    EXEC dbo.usp_CreateTestTask @TaskCode=@taskCode, @TrayCode=@tray, @OcvStageCode=N'OCV0',
        @TestType=N'Formal', @ChannelCount=3, @OperatorName=N'Verification';
    SELECT @taskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@taskCode;
    DELETE @results;
    INSERT @results(ChannelNo, BatteryCode, ExecutionOrder, VoltageVolt, RawResistanceMilliohm,
        CalibrationValueMilliohm, FinalResistanceMilliohm, IsNg, ResultSource)
    VALUES (2, @ngCell, 2, 3.400000000, 1.500000, 0, 1.500000, 1, N'FormalTest'),
           (3, @auditCell, 3, 3.410000000, 1.600000, 0, 1.600000, 1, N'FormalTest');
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId, @StageTestTime='2026-10-21T08:00:00.000', @Results=@results;

    -- An NG retest that overwrites the current result must update the summary.
    DECLARE @ngResultId bigint;
    SELECT @ngResultId=TestResultId FROM dbo.TestResult WHERE BatteryCode=@ngCell;
    EXEC dbo.usp_SaveNgRetest @BatteryCode=@ngCell, @TrayCode=@tray, @ChannelNo=2,
        @TrayPosition=N'1-2', @OriginalVoltage=3.400, @OriginalResistance=1.500,
        @OriginalResult=N'NG', @RetestVoltage=3.425, @RetestResistance=1.250,
        @RetestRawResistanceMilliohm=1.250, @CalibrationValueMilliohm=0,
        @RetestFinalResistanceMilliohm=1.250, @RetestResult=N'OK',
        @RetestTime='2026-10-21T09:30:00.000', @OverwriteOriginal=1,
        @OperatorName=N'Verification', @MeterPort=N'TEST', @SourceTestResultId=@ngResultId,
        @RetestOperationId='11111111-1111-1111-1111-111111111111';
    -- The existing retest API accepts SQL real; compare with its actual persisted
    -- voltage rather than treating binary floating point as an exact decimal.
    IF NOT EXISTS (SELECT 1 FROM dbo.CellOcvSummary s INNER JOIN dbo.TestResult r ON r.BatteryCode=s.BatteryCode
        WHERE s.BatteryCode=@ngCell AND ABS(s.Vol0-3.425000000)<0.000001
          AND s.Vol0=r.VoltageVolt AND s.Res0=1.250000 AND s.Time0='2026-10-21T09:30:00.000')
        RAISERROR(N'Overwriting an NG result did not update its OCV summary.', 16, 1);

    -- Audit-only retest must preserve the measured result and summary.
    DECLARE @auditResultId bigint;
    SELECT @auditResultId=TestResultId FROM dbo.TestResult WHERE BatteryCode=@auditCell;
    EXEC dbo.usp_SaveNgRetest @BatteryCode=@auditCell, @TrayCode=@tray, @ChannelNo=3,
        @TrayPosition=N'1-3', @OriginalVoltage=3.410, @OriginalResistance=1.600,
        @OriginalResult=N'NG', @RetestVoltage=3.430, @RetestResistance=1.300,
        @RetestRawResistanceMilliohm=1.300, @CalibrationValueMilliohm=0,
        @RetestFinalResistanceMilliohm=1.300, @RetestResult=N'OK',
        @RetestTime='2026-10-21T09:45:00.000', @OverwriteOriginal=0,
        @OperatorName=N'Verification', @MeterPort=N'TEST', @SourceTestResultId=@auditResultId,
        @RetestOperationId='22222222-2222-2222-2222-222222222222';
    IF NOT EXISTS (SELECT 1 FROM dbo.CellOcvSummary WHERE BatteryCode=@auditCell AND Vol0=3.410000000 AND Res0=1.600000 AND Time0='2026-10-21T08:00:00.000')
        RAISERROR(N'Audit-only NG retest changed the OCV summary.', 16, 1);
    IF NOT EXISTS (SELECT 1 FROM dbo.TestResult WHERE TestResultId=@auditResultId AND VoltageVolt=3.410 AND IsNg=1)
        RAISERROR(N'Audit-only NG retest changed the current TestResult row.', 16, 1);

    -- All 256 cells accumulate in the same table, even when OCV1 arrives first.
    DECLARE @batchPrefix nvarchar(100)=N'BATCH-' + @suffix + N'-';
    DECLARE @channel int=1;
    SET @taskCode=@tray + N'-BATCH-OCV1';
    EXEC dbo.usp_CreateTestTask @TaskCode=@taskCode,@TrayCode=@tray,@OcvStageCode=N'OCV1',
        @TestType=N'Manual',@ChannelCount=256;
    SELECT @taskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@taskCode;
    DELETE @results;
    WHILE @channel<=256
    BEGIN
        INSERT @results(ChannelNo,BatteryCode,VoltageVolt,FinalResistanceMilliohm,IsNg,ResultSource)
        VALUES(@channel,@batchPrefix+CONVERT(nvarchar(3),@channel),3.490000000,1.100000,0,N'ManualTest');
        SET @channel=@channel+1;
    END
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId,@StageTestTime='2026-10-23T01:00:00.000',@Results=@results;
    IF (SELECT COUNT(*) FROM dbo.CellOcvSummary WHERE BatteryCode LIKE @batchPrefix+N'%' AND Vol0 IS NULL AND K1 IS NULL AND K2 IS NULL)<>256
        RAISERROR(N'All cells must be summarized; missing stages must leave K NULL.',16,1);

    DECLARE @batchOcv1 bigint=@taskId;
    SET @taskCode=@tray + N'-BATCH-OCV0';
    EXEC dbo.usp_CreateTestTask @TaskCode=@taskCode,@TrayCode=@tray,@OcvStageCode=N'OCV0',
        @TestType=N'Formal',@ChannelCount=256;
    SELECT @taskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@taskCode;
    UPDATE @results SET VoltageVolt=3.500000000,FinalResistanceMilliohm=1.000000;
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId,@StageTestTime='2026-10-21T23:00:00.000',@Results=@results;
    IF (SELECT COUNT(*) FROM dbo.CellOcvSummary WHERE BatteryCode LIKE @batchPrefix+N'%' AND K1=-0.000384615 AND K2 IS NULL)<>256
        RAISERROR(N'Out-of-order stages or a 26-hour cross-day interval calculated incorrectly.',16,1);

    -- Reuse a task and save just one channel. Other cells keep their original time.
    DELETE @results WHERE ChannelNo<>1;
    UPDATE @results SET VoltageVolt=3.480000000,FinalResistanceMilliohm=1.200000;
    EXEC dbo.usp_SaveTestResults @TestTaskId=@batchOcv1,@StageTestTime='2026-10-23T03:00:00.000',@Results=@results;
    IF NOT EXISTS(SELECT 1 FROM dbo.CellOcvSummary WHERE BatteryCode=@batchPrefix+N'1' AND K1=-0.000714286 AND Time1='2026-10-23T03:00:00.000')
        RAISERROR(N'Partial save did not update the selected cell.',16,1);
    IF (SELECT COUNT(*) FROM dbo.CellOcvSummary WHERE BatteryCode LIKE @batchPrefix+N'%' AND Time1='2026-10-23T01:00:00.000')<>255
        RAISERROR(N'Partial save changed other cells.',16,1);

    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId,@StageTestTime='2026-10-23T03:00:00.000',@Results=@results;
    IF NOT EXISTS(SELECT 1 FROM dbo.CellOcvSummary WHERE BatteryCode=@batchPrefix+N'1' AND K1 IS NULL)
        RAISERROR(N'Zero elapsed time must leave K NULL.',16,1);
    UPDATE @results SET VoltageVolt=NULL;
    EXEC dbo.usp_SaveTestResults @TestTaskId=@batchOcv1,@StageTestTime='2026-10-23T04:00:00.000',@Results=@results;
    IF NOT EXISTS(SELECT 1 FROM dbo.CellOcvSummary WHERE BatteryCode=@batchPrefix+N'1' AND Vol1 IS NULL AND K1 IS NULL AND K2 IS NULL)
        RAISERROR(N'Missing voltage must leave K NULL.',16,1);

    -- A one-second interval spanning midnight must retain millisecond times.
    UPDATE @results SET VoltageVolt=3.500000000;
    EXEC dbo.usp_SaveTestResults @TestTaskId=@taskId,@StageTestTime='2026-10-23T23:59:59.500',@Results=@results;
    UPDATE @results SET VoltageVolt=3.500001000;
    EXEC dbo.usp_SaveTestResults @TestTaskId=@batchOcv1,@StageTestTime='2026-10-24T00:00:00.500',@Results=@results;
    IF NOT EXISTS(SELECT 1 FROM dbo.CellOcvSummary WHERE BatteryCode=@batchPrefix+N'1' AND K1=0.003600000
        AND Time0='2026-10-23T23:59:59.500' AND Time1='2026-10-24T00:00:00.500')
        RAISERROR(N'Millisecond measurement times or midnight interval calculated incorrectly.',16,1);

    DELETE @summary;
    DECLARE @trimmedCode nvarchar(100)=N'  '+@cell+N'  ';
    INSERT @summary EXEC dbo.usp_GetCellOcvSummary @BatteryCode=@trimmedCode;
    IF (SELECT COUNT(*) FROM @summary)<>1 RAISERROR(N'Lookup must trim the cell code.',16,1);
    DELETE @summary;
    INSERT @summary EXEC dbo.usp_GetCellOcvSummary @BatteryCode=N'UNKNOWN-CELL-VERIFY';
    IF EXISTS(SELECT 1 FROM @summary) RAISERROR(N'Unknown cell lookup should be empty.',16,1);
    IF (SELECT COUNT(*) FROM dbo.CellOcvSummary WHERE TrayCode=@tray)<>259
        RAISERROR(N'All cells must coexist as exactly one row per code.',16,1);

    ROLLBACK TRANSACTION;
    PRINT N'PASS: 256 cells, staged and out-of-order OCV, K1/K2, cross-day/millisecond intervals, partial/repeat saves, missing values, lookup, and NG retest paths.';
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    DECLARE @ErrorMessage nvarchar(4000), @ErrorSeverity int, @ErrorState int;
    SELECT @ErrorMessage=ERROR_MESSAGE(), @ErrorSeverity=ERROR_SEVERITY(), @ErrorState=ERROR_STATE();
    RAISERROR(N'%s', @ErrorSeverity, @ErrorState, @ErrorMessage);
END CATCH;
GO

-- Force summary failure after the current-result write. Both ordinary saves
-- and NG overwrites must roll back the entire transaction, including fixtures.
DECLARE @mode int=0;
WHILE @mode<2
BEGIN
    DECLARE @atomicCode nvarchar(100)=N'SUMMARY-ATOMIC-'+REPLACE(CONVERT(nvarchar(36),NEWID()),N'-',N'');
    DECLARE @atomicTask bigint,@atomicResult bigint,@rejected bit=0,@error nvarchar(4000);
    DECLARE @atomicResults dbo.TestResultInputType;
    DELETE @atomicResults;
    BEGIN TRY
        BEGIN TRANSACTION;
        EXEC dbo.usp_CreateTestTask @TaskCode=@atomicCode,@TrayCode=@atomicCode,@OcvStageCode=N'OCV0',@TestType=N'Formal',@ChannelCount=1;
        SELECT @atomicTask=TestTaskId FROM dbo.TestTask WHERE TaskCode=@atomicCode;
        INSERT @atomicResults(ChannelNo,BatteryCode,VoltageVolt,FinalResistanceMilliohm,IsNg,ResultSource)
        VALUES(1,@atomicCode,3.500000000,1.000000,1,N'FormalTest');
        EXEC dbo.usp_SaveTestResults @TestTaskId=@atomicTask,@StageTestTime='2026-10-21T08:00:00',@Results=@atomicResults;
        SELECT @atomicResult=TestResultId FROM dbo.TestResult WHERE BatteryCode=@atomicCode;
        EXEC(N'CREATE TRIGGER dbo.tr_VerifySummaryAtomicRollback ON dbo.CellOcvSummary AFTER INSERT,UPDATE AS
            BEGIN IF EXISTS(SELECT 1 FROM inserted WHERE BatteryCode LIKE N''SUMMARY-ATOMIC-%'')
                RAISERROR(N''Injected summary failure'',16,1); END');
        IF @mode=0
        BEGIN
            UPDATE @atomicResults SET VoltageVolt=3.600000000;
            EXEC dbo.usp_SaveTestResults @TestTaskId=@atomicTask,@StageTestTime='2026-10-21T10:00:00',@Results=@atomicResults;
        END
        ELSE
            EXEC dbo.usp_SaveNgRetest @BatteryCode=@atomicCode,@TrayCode=@atomicCode,@ChannelNo=1,@TrayPosition=N'1-1',
                @OriginalVoltage=3.5,@OriginalResistance=1,@OriginalResult=N'NG',@RetestVoltage=3.6,@RetestResistance=1.2,
                @RetestRawResistanceMilliohm=1.2,@CalibrationValueMilliohm=0,@RetestFinalResistanceMilliohm=1.2,
                @RetestResult=N'OK',@RetestTime='2026-10-21T10:00:00',@OverwriteOriginal=1,
                @OperatorName=N'Verification',@MeterPort=N'TEST',@SourceTestResultId=@atomicResult;
        ROLLBACK TRANSACTION;
    END TRY
    BEGIN CATCH
        SET @error=ERROR_MESSAGE();
        IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
        IF @error LIKE N'%Injected summary failure%' SET @rejected=1;
    END CATCH;
    IF @rejected<>1 OR @@TRANCOUNT<>0
        RAISERROR(N'Summary failure did not reject the save with a complete rollback.',16,1);
    IF EXISTS(SELECT 1 FROM dbo.TestResult WHERE BatteryCode=@atomicCode)
        OR EXISTS(SELECT 1 FROM dbo.CellOcvSummary WHERE BatteryCode=@atomicCode)
        OR EXISTS(SELECT 1 FROM dbo.OCV_RETEST_DATA WHERE BatteryCode=@atomicCode)
        OR EXISTS(SELECT 1 FROM dbo.TestTask WHERE TaskCode=@atomicCode)
        OR OBJECT_ID(N'dbo.tr_VerifySummaryAtomicRollback',N'TR') IS NOT NULL
        RAISERROR(N'Summary failure left partial data or a verification trigger behind.',16,1);
    SET @mode=@mode+1;
END
PRINT N'PASS: normal save and NG overwrite roll back atomically on summary failure.';
DECLARE @blankRejected bit=0;
BEGIN TRY
    EXEC dbo.usp_GetCellOcvSummary @BatteryCode=N'  ';
END TRY
BEGIN CATCH
    IF ERROR_MESSAGE() LIKE N'%BatteryCode is required%' SET @blankRejected=1;
END CATCH;
IF @blankRejected<>1 RAISERROR(N'Blank summary lookup must be rejected.',16,1);
PRINT N'PASS: blank lookup rejected.';
GO
