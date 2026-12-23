-- 量測前執行（system 連 FREEPDB1）：記錄每一步的實際列數與時間，並清掉舊的 cursor，量到的只有這一輪
ALTER SYSTEM SET statistics_level = ALL;
ALTER SYSTEM FLUSH SHARED_POOL;
EXIT
