-- Backing tables for SyntheticHeadAndData.dtsx (run against .\SQLFORPOC_2022 / SsisPoC).
USE SsisPoC;
IF OBJECT_ID('dbo.SyntheticHeadDataDi') IS NOT NULL DROP TABLE dbo.SyntheticHeadDataDi;
IF OBJECT_ID('dbo.SyntheticHeadDataIe') IS NOT NULL DROP TABLE dbo.SyntheticHeadDataIe;
CREATE TABLE dbo.SyntheticHeadDataDi (Line nvarchar(100) NOT NULL);
CREATE TABLE dbo.SyntheticHeadDataIe (Line nvarchar(100) NOT NULL);
-- Out of order, with duplicates both within and across the two sources.
INSERT dbo.SyntheticHeadDataDi (Line) VALUES (N'b-line'), (N'a-line'), (N'dup'), (N'dup');
INSERT dbo.SyntheticHeadDataIe (Line) VALUES (N'c-line'), (N'dup'), (N'a-line');
