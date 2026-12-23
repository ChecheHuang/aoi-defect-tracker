-- 計時輪的量測前執行（system 連 FREEPDB1）：statistics_level 用預設的 TYPICAL，清掉舊的 cursor，量到的只有這一輪。
-- 不能用 ALL：那會替每一列記錄執行統計，全表掃描被拖慢得比較多，調整前後的差距會被放大
ALTER SYSTEM SET statistics_level = TYPICAL;
ALTER SYSTEM FLUSH SHARED_POOL;
EXIT
