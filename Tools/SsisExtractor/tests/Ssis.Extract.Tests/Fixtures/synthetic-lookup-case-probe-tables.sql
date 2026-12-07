-- Backing tables for SyntheticLookupCaseProbe.dtsx (P2.5 dtexec parity probe).
-- Reference key is lowercase 'canada'; input is 'Canada'. Row 1 ('Canada') is the probe: a
-- case-sensitive match lands it in the no-match destination; a case-insensitive match drops it.
-- Row 2 ('canada') is an exact match and must never reach the no-match destination.
IF OBJECT_ID('dbo.SyntheticLookupCaseProbeTarget', 'U') IS NOT NULL DROP TABLE dbo.SyntheticLookupCaseProbeTarget;
IF OBJECT_ID('dbo.SyntheticLookupCaseProbeReference', 'U') IS NOT NULL DROP TABLE dbo.SyntheticLookupCaseProbeReference;
IF OBJECT_ID('dbo.SyntheticLookupCaseProbeSource', 'U') IS NOT NULL DROP TABLE dbo.SyntheticLookupCaseProbeSource;
GO

CREATE TABLE dbo.SyntheticLookupCaseProbeSource (
    ID   INT           NOT NULL,
    Name NVARCHAR(100) NOT NULL
);
CREATE TABLE dbo.SyntheticLookupCaseProbeReference (
    ExistingName NVARCHAR(100) NOT NULL
);
CREATE TABLE dbo.SyntheticLookupCaseProbeTarget (
    ID   INT           NOT NULL,
    Name NVARCHAR(100) NOT NULL
);
GO

INSERT dbo.SyntheticLookupCaseProbeSource (ID, Name) VALUES (1, N'Canada'), (2, N'canada');
INSERT dbo.SyntheticLookupCaseProbeReference (ExistingName) VALUES (N'canada');
GO
