-- Backing tables for SyntheticCondSplitBranchDconv.dtsx (2026-12): a Conditional Split whose
-- "Late" branch passes through its OWN Data Conversion before its destination (~3 real client
-- packages), while the default "Early" branch goes straight to its destination.
-- ID > 2 routes to Late: row 3 converts, row 4 ("abc") fails the conversion and (IgnoreFailure)
-- becomes NULL.
USE SsisPoC;
GO

DROP TABLE IF EXISTS dbo.SyntheticCondSplitBranchDconvInput;
CREATE TABLE dbo.SyntheticCondSplitBranchDconvInput (
    ID INT NOT NULL,
    CustomerIdText NVARCHAR(50) NULL
);
INSERT INTO dbo.SyntheticCondSplitBranchDconvInput (ID, CustomerIdText) VALUES
    (1, N'11'), (2, N'22'), (3, N'33'), (4, N'abc');

DROP TABLE IF EXISTS dbo.SyntheticCondSplitBranchDconvLate;
CREATE TABLE dbo.SyntheticCondSplitBranchDconvLate (
    ID INT NOT NULL,
    CustomerId_i4 INT NULL
);

DROP TABLE IF EXISTS dbo.SyntheticCondSplitBranchDconvEarly;
CREATE TABLE dbo.SyntheticCondSplitBranchDconvEarly (
    ID INT NOT NULL,
    CustomerIdText NVARCHAR(50) NULL
);
