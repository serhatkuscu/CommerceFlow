-- One row per order waiting for the ERP. The primary key is what makes the consumer idempotent:
-- a repeated "OrderCreated" message cannot add the same order twice.
CREATE TABLE dbo.ErpExportRequests
(
    OrderId         INT              NOT NULL CONSTRAINT PK_ErpExportRequests PRIMARY KEY,
    MessageId       UNIQUEIDENTIFIER NOT NULL,
    RequestedAtUtc  DATETIME2        NOT NULL CONSTRAINT DF_ErpExportRequests_RequestedAtUtc DEFAULT (SYSUTCDATETIME())
);
