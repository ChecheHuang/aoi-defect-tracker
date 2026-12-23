-- 抓計畫那一輪的量測前執行（system 連 FREEPDB1）：statistics_level = ALL，DBMS_XPLAN 才有每一步的實際列數與 buffers。
-- 這一輪的時間不採用（逐列統計有額外開銷），只看 plans-oracle.sql 的輸出；量完再跑 reset-oracle.sql 改回 TYPICAL
ALTER SYSTEM SET statistics_level = ALL;
ALTER SYSTEM FLUSH SHARED_POOL;
EXIT
