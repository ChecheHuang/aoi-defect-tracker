-- 第一版嘗試（沒有採用，留著讓結果可以重現）：只換索引、不改查詢。見 docs/design.md〈資料庫效能〉
DROP INDEX IX_INSPECTION_RESULTS_InspectedAtUtc ON INSPECTION_RESULTS;
DROP INDEX IX_INSPECTION_RESULTS_ReviewStatus ON INSPECTION_RESULTS;
CREATE INDEX V1_Report ON INSPECTION_RESULTS (InspectedAtUtc, MachineId, AoiVerdict, DefectType, ReviewStatus);
CREATE INDEX V1_ReviewStatus_InspectedAtUtc ON INSPECTION_RESULTS (ReviewStatus, InspectedAtUtc);
