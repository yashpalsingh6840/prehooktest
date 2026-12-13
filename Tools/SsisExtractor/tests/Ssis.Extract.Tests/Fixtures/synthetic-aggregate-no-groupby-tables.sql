-- Backing tables for SyntheticAggregateNoGroupBy.dtsx (2026-12, a real client gap: an Aggregate
-- with NO GroupBy column used as a row-count footer, ~6 packages).
--
-- Seed deliberately includes one NULL CustomerID so Count (excludes NULL) and CountAll
-- (includes it) differ: 3 rows, 2 non-NULL ids. To probe the EMPTY-input behaviour, truncate
-- the source table and re-run.
USE SsisPoC;
GO

DROP TABLE IF EXISTS dbo.SyntheticAggNoGroupSource;
CREATE TABLE dbo.SyntheticAggNoGroupSource (
    CustomerID NVARCHAR(50) NULL
);
INSERT INTO dbo.SyntheticAggNoGroupSource (CustomerID) VALUES (N'C1'), (N'C2'), (NULL);

DROP TABLE IF EXISTS dbo.SyntheticAggNoGroupTarget;
CREATE TABLE dbo.SyntheticAggNoGroupTarget (
    TotalRows BIGINT NOT NULL,
    NonNullIds BIGINT NOT NULL
);
