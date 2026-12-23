-- 灌效能量測用的大量檢測結果（Oracle）。用法：sqlplus aoi/<密碼>@//localhost:1521/FREEPDB1 @seed-oracle.sql <筆數> <天數>
-- 資料完全由列號 n 算出來（不用亂數），每次產生的內容都一樣，SQL Server 版（seed-sqlserver.sql）也用同一套公式。
--   檢測時間：結束日（台灣 2026-12-13 結束）往前 <天數> 天，平均分布
--   機台：n 除以 3 的餘數；NG 率 AOI-01 3%、AOI-02 5%、AOI-03 8%（跟 samples/ 相同）
--   缺陷：刮傷 35%、異物 30%、色不均 15%、壞點 12%、其他 8%
--   複判：最後 7 天的 NG 待複判，更早的 70% 真不良、30% 誤判
SET VERIFY OFF
SET TIMING ON
WHENEVER SQLERROR EXIT FAILURE

DEFINE row_count = &1
DEFINE day_count = &2

-- 一天一筆匯入紀錄，Id 從 1 開始，所以要在空的資料表上執行
INSERT INTO "INSPECTION_BATCHES" ("FileName", "ImportedAtUtc", "TotalRows", "AcceptedRows")
SELECT 'perf-day-' || LPAD(LEVEL, 3, '0') || '.csv', SYSTIMESTAMP AT TIME ZONE 'UTC', 0, 0
FROM dual CONNECT BY LEVEL <= &day_count;

INSERT /*+ APPEND */ INTO "INSPECTION_RESULTS"
  ("BatchId", "MachineId", "PanelSerial", "InspectedAtUtc", "AoiVerdict", "DefectType", "ReviewStatus", "ReviewedBy", "ReviewedAtUtc")
WITH numbers AS (
  SELECT hi.b * 1000 + lo.a AS n
  FROM (SELECT LEVEL - 1 AS a FROM dual CONNECT BY LEVEL <= 1000) lo
  CROSS JOIN (SELECT LEVEL - 1 AS b FROM dual CONNECT BY LEVEL <= CEIL(&row_count / 1000)) hi
),
panels AS (
  SELECT n,
         FLOOR(n * &day_count / &row_count) AS day_index,
         MOD(n, 3) + 1 AS machine_id,
         MOD(n * 7919, 10007) AS ng_roll,
         MOD(n * 104729, 100) AS defect_roll,
         MOD(n * 31, 10) AS review_roll
  FROM numbers
  WHERE n < &row_count
),
judged AS (
  SELECT p.*,
         CASE WHEN ng_roll < DECODE(machine_id, 1, 300, 2, 500, 800) THEN 'Ng' ELSE 'Ok' END AS verdict
  FROM panels p
)
SELECT day_index + 1,
       machine_id,
       'PF' || LPAD(n, 9, '0'),
       TIMESTAMP '2026-12-13 16:00:00' - NUMTODSINTERVAL(&day_count, 'DAY') + NUMTODSINTERVAL(FLOOR(n * &day_count * 86400 / &row_count), 'SECOND'),
       verdict,
       CASE WHEN verdict = 'Ok' THEN NULL
            WHEN defect_roll < 35 THEN 'Scratch' WHEN defect_roll < 65 THEN 'Particle'
            WHEN defect_roll < 80 THEN 'Mura' WHEN defect_roll < 92 THEN 'DeadPixel' ELSE 'Other' END,
       CASE WHEN verdict = 'Ok' THEN 'NotRequired'
            WHEN day_index >= &day_count - 7 THEN 'Pending'
            WHEN review_roll < 7 THEN 'ConfirmedDefect' ELSE 'FalseCall' END,
       CASE WHEN verdict = 'Ng' AND day_index < &day_count - 7 THEN 'qa' END,
       CASE WHEN verdict = 'Ng' AND day_index < &day_count - 7
            THEN TIMESTAMP '2026-12-13 16:00:00' - NUMTODSINTERVAL(&day_count, 'DAY') + NUMTODSINTERVAL(FLOOR(n * &day_count * 86400 / &row_count) + 3600, 'SECOND') END
FROM judged;

COMMIT;

-- 灌完資料要重新收集統計，不然最佳化器還以為資料表是空的
EXEC DBMS_STATS.GATHER_SCHEMA_STATS(ownname => USER, cascade => TRUE);

SELECT "AoiVerdict", "ReviewStatus", COUNT(*) FROM "INSPECTION_RESULTS" GROUP BY "AoiVerdict", "ReviewStatus" ORDER BY 1, 2;
EXIT
