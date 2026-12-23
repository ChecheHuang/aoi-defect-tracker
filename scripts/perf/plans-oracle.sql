-- 列出 API 對 INSPECTION_RESULTS 下過的查詢：每次執行平均的時間與邏輯讀取，以及最後一次執行的實際計畫（含實際列數與 buffers）。
-- 用 system 連進 FREEPDB1 執行（要讀 V$SQL）。打 API 之前先跑 reset-oracle-allstats.sql（statistics_level=ALL），
-- 實際列數與 buffers 才有值；這一輪的時間不採用。
SET LINESIZE 250
SET PAGESIZE 0
SET LONG 100000
SET FEEDBACK OFF
SET VERIFY OFF
COLUMN plan_table_output FORMAT A250

SELECT '### sql_id=' || sql_id || ' child=' || child_number
       || ' 執行 ' || executions || ' 次，平均 ' || ROUND(elapsed_time / NULLIF(executions, 0) / 1000, 1) || ' ms、'
       || ROUND(buffer_gets / NULLIF(executions, 0)) || ' buffer gets' || CHR(10) || SUBSTR(sql_text, 1, 160)
FROM v$sql
WHERE parsing_schema_name = 'AOI' AND sql_text LIKE '%INSPECTION_RESULTS%' AND sql_text NOT LIKE '%v$sql%' AND executions > 0
ORDER BY elapsed_time / NULLIF(executions, 0) DESC;

SELECT t.plan_table_output
FROM v$sql s,
     TABLE(DBMS_XPLAN.DISPLAY_CURSOR(s.sql_id, s.child_number, 'ALLSTATS LAST -ROWS')) t
WHERE s.parsing_schema_name = 'AOI' AND s.sql_text LIKE '%INSPECTION_RESULTS%' AND s.sql_text NOT LIKE '%v$sql%' AND s.executions > 0;
EXIT
