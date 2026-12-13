/*
    Backing tables for Fixtures/SyntheticMulticastSplit.dtsx: OLE DB Source -> Multicast ->
    { Conditional Split (Amount > 1000 -> High, default -> Low), plain destination All }.
    Safe to drop/recreate. Seed spans the boundary (Amount = 1000 routes to Low).
        sqlcmd -S ".\SQLFORPOC_2022" -E -i <this file>
*/
USE SsisPoC;
GO
DROP TABLE IF EXISTS dbo.SyntheticMulticastSplitInput, dbo.SyntheticMulticastSplitHigh, dbo.SyntheticMulticastSplitLow, dbo.SyntheticMulticastSplitAll;
GO
CREATE TABLE dbo.SyntheticMulticastSplitInput (ID INT NOT NULL, Amount DECIMAL(10,2) NOT NULL);
CREATE TABLE dbo.SyntheticMulticastSplitHigh  (ID INT NOT NULL, Amount DECIMAL(10,2) NOT NULL);
CREATE TABLE dbo.SyntheticMulticastSplitLow   (ID INT NOT NULL, Amount DECIMAL(10,2) NOT NULL);
CREATE TABLE dbo.SyntheticMulticastSplitAll   (ID INT NOT NULL, Amount DECIMAL(10,2) NOT NULL);
INSERT dbo.SyntheticMulticastSplitInput VALUES (1, 500.00), (2, 1500.00), (3, 1000.00), (4, 2500.50);
GO
