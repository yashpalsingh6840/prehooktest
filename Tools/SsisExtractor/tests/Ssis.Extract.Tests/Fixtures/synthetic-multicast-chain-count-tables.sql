/*
    Backing tables for Fixtures/SyntheticMulticastChainCount.dtsx: Source -> Multicast A ->
    { Multicast B -> { B1, dead-end RowCount CountDead }, RowCount CountMid -> B2 }, then a Script Task
    reads both counts and logs them. Safe to drop/recreate.
        sqlcmd -S ".\SQLFORPOC_2022" -E -i <this file>
*/
USE SsisPoC;
GO
DROP TABLE IF EXISTS dbo.SyntheticMulticastChainCountInput, dbo.SyntheticMulticastChainCountB1, dbo.SyntheticMulticastChainCountB2, dbo.SyntheticMulticastChainCountLog;
GO
CREATE TABLE dbo.SyntheticMulticastChainCountInput (ID INT NOT NULL, Name NVARCHAR(50) NOT NULL);
CREATE TABLE dbo.SyntheticMulticastChainCountB1    (ID INT NOT NULL, Name NVARCHAR(50) NOT NULL);
CREATE TABLE dbo.SyntheticMulticastChainCountB2    (ID INT NOT NULL, Name NVARCHAR(50) NOT NULL);
CREATE TABLE dbo.SyntheticMulticastChainCountLog   (CountDead INT NOT NULL, CountMid INT NOT NULL);
INSERT dbo.SyntheticMulticastChainCountInput VALUES (1,N'Alice'),(2,N'Bob'),(3,N'Carol'),(4,N'Dave');
GO
