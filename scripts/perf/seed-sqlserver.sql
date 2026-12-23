-- 灌效能量測用的大量檢測結果（SQL Server）。用法：sqlcmd -v RowCount=1000000 DayCount=60 -i seed-sqlserver.sql
-- 公式與 seed-oracle.sql 相同（見那邊的說明），兩邊的資料分布一樣。
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @rows bigint = $(RowCount), @days bigint = $(DayCount);
DECLARE @end datetime2(7) = '2026-12-13T16:00:00';
DECLARE @start datetime2(7) = DATEADD(day, -@days, @end);
DECLARE @t0 datetime2 = SYSDATETIME();

-- 一天一筆匯入紀錄，Id 從 1 開始，所以要在空的資料表上執行
INSERT INTO INSPECTION_BATCHES (FileName, ImportedAtUtc, TotalRows, AcceptedRows)
SELECT TOP (@days) CONCAT('perf-day-', RIGHT('00' + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS varchar(3)), 3), '.csv'), SYSUTCDATETIME(), 0, 0
FROM sys.all_objects;

WITH numbers AS (
  SELECT TOP (@rows) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS bigint) AS n
  FROM sys.all_columns a CROSS JOIN sys.all_columns b CROSS JOIN sys.all_columns c
),
panels AS (
  SELECT n,
         n * @days / @rows AS day_index,
         n % 3 + 1 AS machine_id,
         n * 7919 % 10007 AS ng_roll,
         n * 104729 % 100 AS defect_roll,
         n * 31 % 10 AS review_roll
  FROM numbers
),
judged AS (
  SELECT p.*, CASE WHEN ng_roll < CASE machine_id WHEN 1 THEN 300 WHEN 2 THEN 500 ELSE 800 END THEN 'Ng' ELSE 'Ok' END AS verdict
  FROM panels p
)
INSERT INTO INSPECTION_RESULTS WITH (TABLOCK)
  (BatchId, MachineId, PanelSerial, InspectedAtUtc, AoiVerdict, DefectType, ReviewStatus, ReviewedBy, ReviewedAtUtc)
SELECT day_index + 1,
       machine_id,
       CONCAT('PF', RIGHT('000000000' + CAST(n AS varchar(9)), 9)),
       DATEADD(second, n * (@days * 86400) / @rows, @start),
       verdict,
       CASE WHEN verdict = 'Ok' THEN NULL
            WHEN defect_roll < 35 THEN 'Scratch' WHEN defect_roll < 65 THEN 'Particle'
            WHEN defect_roll < 80 THEN 'Mura' WHEN defect_roll < 92 THEN 'DeadPixel' ELSE 'Other' END,
       CASE WHEN verdict = 'Ok' THEN 'NotRequired'
            WHEN day_index >= @days - 7 THEN 'Pending'
            WHEN review_roll < 7 THEN 'ConfirmedDefect' ELSE 'FalseCall' END,
       CASE WHEN verdict = 'Ng' AND day_index < @days - 7 THEN 'qa' END,
       CASE WHEN verdict = 'Ng' AND day_index < @days - 7 THEN DATEADD(second, n * (@days * 86400) / @rows + 3600, @start) END
FROM judged;

PRINT CONCAT('寫入耗時（毫秒）：', DATEDIFF(millisecond, @t0, SYSDATETIME()));

-- 灌完資料重建統計，最佳化器才知道資料量
UPDATE STATISTICS INSPECTION_RESULTS WITH FULLSCAN;

SELECT AoiVerdict, ReviewStatus, COUNT(*) AS Panels FROM INSPECTION_RESULTS GROUP BY AoiVerdict, ReviewStatus ORDER BY 1, 2;
