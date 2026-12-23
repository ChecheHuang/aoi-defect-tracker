-- 列出 API 對 INSPECTION_RESULTS 下過的查詢：每次執行平均的時間與邏輯讀取，以及快取計畫裡存取資料表與索引的運算子。
-- 量測前先跑 reset-sqlserver.sql 清掉計畫快取，量到的只有這一輪。
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan'),
stats AS (
  SELECT qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset, qs.execution_count,
         CAST(qs.total_elapsed_time / 1000.0 / qs.execution_count AS decimal(10, 1)) AS avg_ms,
         qs.total_logical_reads / qs.execution_count AS avg_logical_reads,
         qs.last_rows,
         SUBSTRING(st.text, qs.statement_start_offset / 2 + 1, 120) AS query_head
  FROM sys.dm_exec_query_stats qs
  CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
  WHERE st.text LIKE '%INSPECTION_RESULTS%' AND st.text NOT LIKE '%dm_exec_query_stats%'
)
SELECT s.execution_count AS execs, s.avg_ms, s.avg_logical_reads, s.last_rows,
       REPLACE(REPLACE(s.query_head, CHAR(13), ' '), CHAR(10), ' ') AS query_head,
       STUFF((
         SELECT DISTINCT ' | ' + op.value('@PhysicalOp', 'varchar(60)') + ' ' + ISNULL(obj.value('@Index', 'varchar(128)'), '')
         FROM sys.dm_exec_text_query_plan(s.plan_handle, s.statement_start_offset, s.statement_end_offset) tp
         CROSS APPLY (SELECT TRY_CAST(tp.query_plan AS xml) AS x) px
         CROSS APPLY px.x.nodes('//RelOp') r(op)
         OUTER APPLY op.nodes('./*/Object[@Table="[INSPECTION_RESULTS]"]') o(obj)
         WHERE obj.exist('.') = 1
         FOR XML PATH('')), 1, 3, '') AS inspection_results_access
FROM stats s
ORDER BY s.avg_ms DESC;
