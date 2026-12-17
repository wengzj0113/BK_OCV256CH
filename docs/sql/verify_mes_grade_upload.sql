-- Open a New Query in SSMS, paste this script, edit the inputs, and press F5.
SET NOCOUNT ON;

DECLARE @TrayId varchar(32);
DECLARE @OcvStage int;
DECLARE @ExpectedCellCount int;

SET @TrayId = 'ZZ008790'; -- Replace with the tray number from the test.
SET @OcvStage = 0;       -- OCV0 = 0, OCV1 = 1, OCV2 = 2.
SET @ExpectedCellCount = NULL; -- Optional: number of cells measured in this test.

IF NULLIF(LTRIM(RTRIM(@TrayId)), '') IS NULL
   OR @OcvStage IS NULL OR @OcvStage NOT IN (0, 1, 2)
   OR @ExpectedCellCount < 1
BEGIN
    RAISERROR('Enter a tray number, OCV stage 0, 1 or 2, and an optional positive cell count.', 16, 1);
    RETURN;
END;

DECLARE @Cells TABLE (
    ChannelNo int NULL,
    CellSn varchar(32) NOT NULL,
    Voltage_V float NULL,
    Resistance_mOhm float NULL
);

INSERT INTO @Cells (ChannelNo, CellSn, Voltage_V, Resistance_mOhm)
SELECT Tf_ChannelNo, Tf_CellSn,
       CASE @OcvStage WHEN 0 THEN tf_Ocv0 WHEN 1 THEN tf_Ocv1 WHEN 2 THEN tf_Ocv2 END,
       CASE @OcvStage WHEN 0 THEN tf_IR0  WHEN 1 THEN tf_IR1  WHEN 2 THEN tf_IR2  END
FROM [ZBakCellData].[dbo].[TB_After_GradeData]
WHERE Tf_TrayId = LTRIM(RTRIM(@TrayId));

SELECT LTRIM(RTRIM(@TrayId)) AS TrayId,
       @OcvStage AS OcvStage,
       @ExpectedCellCount AS ExpectedCellCount,
       COUNT(*) AS MesCellCount,
       COUNT(CASE WHEN Voltage_V IS NOT NULL AND Resistance_mOhm IS NOT NULL THEN 1 END) AS BothValuesPresent,
       COUNT(CASE WHEN (Voltage_V IS NULL AND Resistance_mOhm IS NOT NULL)
                    OR (Voltage_V IS NOT NULL AND Resistance_mOhm IS NULL) THEN 1 END) AS OneValuePresent,
       COUNT(CASE WHEN Voltage_V IS NULL AND Resistance_mOhm IS NULL THEN 1 END) AS BothValuesMissing
FROM @Cells;

-- Compare by cell serial number. Convert local mV to V when needed.
-- Existing values may be from earlier tests. This table has no test timestamp.
SELECT ChannelNo, CellSn, Voltage_V, Resistance_mOhm
FROM @Cells
ORDER BY ChannelNo, CellSn;
