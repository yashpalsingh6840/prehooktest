/* Probe tables for SyntheticDataConversionDate.dtsx: what does Data Conversion to DT_DATE do with each text shape?
   sqlcmd -S ".\SQLFORPOC_2022" -E -i Tools\SsisExtractor\tests\Ssis.Extract.Tests\Fixtures\synthetic-data-conversion-date-tables.sql */
USE SsisPoC;
DROP TABLE IF EXISTS dbo.SyntheticDataConversionDateInput;
CREATE TABLE dbo.SyntheticDataConversionDateInput (ID INT NOT NULL, DateText NVARCHAR(50) NULL);
INSERT INTO dbo.SyntheticDataConversionDateInput (ID, DateText) VALUES
    (1, N'2020-01-15'), (2, N'01-15-2020'), (3, N'05-06-2020'), (4, N'2020-01-15 13:45:10'),
    (5, N' 2020-01-15 '), (6, N'20200115'), (7, N''), (8, NULL), (9, N'2020-02-30'),
    (10, N'abc'), (11, N'0001-01-01'), (12, N'1899-12-30'), (13, N'12/31/2020');
DROP TABLE IF EXISTS dbo.SyntheticDataConversionDateTarget;
CREATE TABLE dbo.SyntheticDataConversionDateTarget (ID INT NOT NULL, Val_d DATETIME2(3) NULL);
