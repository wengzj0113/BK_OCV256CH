-- Run only in a disposable OCV_DATA database after applying the current 018 script.
USE [OCV_DATA];
GO
SET NOCOUNT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @Tray nvarchar(100) = N'TRAY-TIME-' + CONVERT(nvarchar(36), NEWID());
    DECLARE @First nvarchar(100) = @Tray + N'-AM';
    DECLARE @Second nvarchar(100) = @Tray + N'-PM';
    DECLARE @Failed nvarchar(100) = @Tray + N'-FAILED';
    DECLARE @Debug nvarchar(100) = @Tray + N'-DEBUG';
    DECLARE @Cell nvarchar(100) = @Tray + N'-CELL';
    DECLARE @DebugCell nvarchar(100) = @Tray + N'-DEBUG-CELL';
    DECLARE @TaskId bigint;
    DECLARE @SourceId bigint;
    DECLARE @Day datetime2(3) = '2026-12-16T00:00:00';
    DECLARE @NextDay datetime2(3) = '2026-12-17T00:00:00';
    DECLARE @Inputs dbo.TestResultInputType;
    DECLARE @Rows TABLE (
        TrayCode nvarchar(100), OcvStage nvarchar(20), ChannelNo int, BatteryCode nvarchar(100),
        VoltageVolt decimal(18,9), FinalResistanceMilliohm decimal(18,6), MeasuredAt datetime2(3)
    );

    EXEC dbo.usp_CreateTestTask @TaskCode=@First, @TrayCode=@Tray,
        @OcvStageCode=N'OCV0', @TestType=N'Formal', @ChannelCount=1;
    SELECT @TaskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@First;
    INSERT @Inputs(ChannelNo, BatteryCode, VoltageVolt, FinalResistanceMilliohm, IsNg, ResultSource)
    VALUES (1, @Cell, 3.5, 20, 0, N'FormalTest');
    EXEC dbo.usp_SaveTestResults @TestTaskId=@TaskId, @StageTestTime='2026-12-16T09:39:07', @Results=@Inputs;
    UPDATE dbo.TestTask SET Status=N'Completed', StartTime='2026-12-16T09:37:00',
        EndTime='2026-12-16T09:39:08', TestRound=5 WHERE TestTaskId=@TaskId;

    EXEC dbo.usp_CreateTestTask @TaskCode=@Second, @TrayCode=@Tray,
        @OcvStageCode=N'OCV0', @TestType=N'Formal', @ChannelCount=1;
    SELECT @TaskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@Second;
    UPDATE @Inputs SET VoltageVolt=3.8, FinalResistanceMilliohm=26, IsNg=1;
    EXEC dbo.usp_SaveTestResults @TestTaskId=@TaskId, @StageTestTime='2026-12-16T14:16:01', @Results=@Inputs;
    UPDATE dbo.TestTask SET Status=N'Completed', StartTime='2026-12-16T14:14:33',
        EndTime='2026-12-16T14:16:02', TestRound=1 WHERE TestTaskId=@TaskId;
    SELECT @SourceId=TestResultId FROM dbo.TestResult WHERE BatteryCode=@Cell;

    EXEC dbo.usp_CreateTestTask @TaskCode=@Failed, @TrayCode=@Tray,
        @OcvStageCode=N'OCV0', @TestType=N'Formal', @ChannelCount=1;
    UPDATE dbo.TestTask SET Status=N'Failed', EndTime='2026-12-16T15:00:00' WHERE TaskCode=@Failed;

    EXEC dbo.usp_CreateTestTask @TaskCode=@Debug, @TrayCode=@Tray,
        @OcvStageCode=N'OCV0', @TestType=N'Debug', @ChannelCount=1;
    SELECT @TaskId=TestTaskId FROM dbo.TestTask WHERE TaskCode=@Debug;
    UPDATE @Inputs SET BatteryCode=@DebugCell, VoltageVolt=2.9, FinalResistanceMilliohm=10, ResultSource=N'Debug';
    EXEC dbo.usp_SaveTestResults @TestTaskId=@TaskId, @StageTestTime='2026-12-16T16:00:00', @Results=@Inputs;
    UPDATE dbo.TestTask SET Status=N'Completed', EndTime='2026-12-16T16:00:01' WHERE TestTaskId=@TaskId;

    INSERT @Rows EXEC dbo.usp_GetTrayResultsByDate @Day, @NextDay, N'OCV0', 0, @Tray;
    IF (SELECT COUNT(*) FROM @Rows) <> 1 OR NOT EXISTS
        (SELECT 1 FROM @Rows WHERE BatteryCode=@Cell AND VoltageVolt=3.8
            AND FinalResistanceMilliohm=26 AND MeasuredAt='2026-12-16T14:16:01')
        RAISERROR('The latest formal query did not return the afternoon values and timestamp.',16,1);

    DELETE @Rows;
    INSERT @Rows EXEC dbo.usp_GetTrayResultsByDate @Day, @NextDay, N'OCV0', 1, @Tray;
    IF (SELECT COUNT(*) FROM @Rows) <> 1 OR NOT EXISTS
        (SELECT 1 FROM @Rows WHERE BatteryCode=@DebugCell AND MeasuredAt='2026-12-16T16:00:00')
        RAISERROR('The debug query did not return its own result.',16,1);

    DELETE @Rows;
    INSERT @Rows EXEC dbo.usp_GetTrayResultsByDate '2026-12-16T14:16:02', @NextDay, N'OCV0', 0, @Tray;
    IF (SELECT COUNT(*) FROM @Rows) <> 1
        RAISERROR('The lower completion-time boundary should be inclusive.',16,1);
    DELETE @Rows;
    INSERT @Rows EXEC dbo.usp_GetTrayResultsByDate @Day, '2026-12-16T14:16:02', N'OCV0', 0, @Tray;
    IF EXISTS (SELECT 1 FROM @Rows)
        RAISERROR('The upper completion-time boundary should be exclusive.',16,1);

    INSERT @Rows EXEC dbo.usp_GetTrayResultsByDate @Day, @NextDay, N'OCV0', 0;
    IF (SELECT COUNT(*) FROM @Rows WHERE TrayCode=@Tray) <> 1
        RAISERROR('The tray list should contain the tray exactly once.',16,1);

    UPDATE dbo.TestResult SET MeasuredAt=NULL WHERE TestResultId=@SourceId;
    DELETE @Rows;
    INSERT @Rows EXEC dbo.usp_GetTrayResultsByDate @Day, @NextDay, N'OCV0', 0, @Tray;
    IF NOT EXISTS (SELECT 1 FROM @Rows WHERE MeasuredAt='2026-12-16T14:16:01')
        RAISERROR('A matching legacy summary should supply the measured time.',16,1);
    UPDATE dbo.CellOcvSummary SET Time0='2026-12-16T09:39:07' WHERE BatteryCode=@Cell;
    DELETE @Rows;
    INSERT @Rows EXEC dbo.usp_GetTrayResultsByDate @Day, @NextDay, N'OCV0', 0, @Tray;
    IF NOT EXISTS (SELECT 1 FROM @Rows WHERE BatteryCode=@Cell AND MeasuredAt IS NULL)
        RAISERROR('An older summary timestamp must not be attached to the afternoon result.',16,1);

    EXEC dbo.usp_SaveNgRetest @BatteryCode=@Cell, @TrayCode=@Tray, @ChannelNo=1,
        @TrayPosition=N'1-1', @OriginalVoltage=3.8, @OriginalResistance=26,
        @OriginalResult=N'NG', @RetestVoltage=3.75, @RetestResistance=25,
        @RetestRawResistanceMilliohm=25, @CalibrationValueMilliohm=0,
        @RetestFinalResistanceMilliohm=25, @RetestResult=N'OK',
        @RetestTime='2026-12-16T17:05:00', @OverwriteOriginal=1,
        @OperatorName=N'Verification', @MeterPort=N'TEST', @SourceTestResultId=@SourceId;

    DELETE @Rows;
    INSERT @Rows EXEC dbo.usp_GetTrayResultsByDate @Day, @NextDay, N'OCV0', 0, @Tray;
    IF NOT EXISTS (SELECT 1 FROM @Rows WHERE BatteryCode=@Cell AND VoltageVolt=3.75
            AND FinalResistanceMilliohm=25 AND MeasuredAt='2026-12-16T17:05:00')
        RAISERROR('An adopted NG retest should update both values and the measurement time.',16,1);

    ROLLBACK TRANSACTION;
    PRINT N'PASS: latest tray results, measured time, date boundaries, failure and debugging filters.';
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    DECLARE @Message nvarchar(2048) = ERROR_MESSAGE();
    RAISERROR(N'%s', 16, 1, @Message);
END CATCH;
