/*
    Synthetic fixture tables for SyntheticDerivedVariable.dtsx: a Derived Column reading package
    variables (@[User::Prefix], @[User::Offset]) and @[System::StartTime]. Safe to drop/recreate.
        sqlcmd -S ".\SQLFORPOC_2022" -E -i Tools\SsisExtractor\tests\Ssis.Extract.Tests\Fixtures\synthetic-derived-variable-tables.sql
*/
USE SsisPoC;
GO
DROP TABLE IF EXISTS dbo.SyntheticDerivedVariableInput;
GO
CREATE TABLE dbo.SyntheticDerivedVariableInput (ID INT NOT NULL, Name NVARCHAR(40) NOT NULL);
GO
INSERT INTO dbo.SyntheticDerivedVariableInput (ID, Name) VALUES (1, N'Alice'), (2, N'Bob'), (3, N'Carol');
GO
DROP TABLE IF EXISTS dbo.SyntheticDerivedVariableTarget;
GO
CREATE TABLE dbo.SyntheticDerivedVariableTarget
(
    ID      INT           NOT NULL,
    Name    NVARCHAR(40)  NOT NULL,
    Tagged  NVARCHAR(60)  NOT NULL,
    Shifted INT           NOT NULL,
    Started DATETIME      NOT NULL
);
GO
