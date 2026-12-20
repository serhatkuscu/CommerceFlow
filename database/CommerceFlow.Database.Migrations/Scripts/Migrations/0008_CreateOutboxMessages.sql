CREATE TABLE dbo.OutboxMessages
(
    MessageId       UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_OutboxMessages PRIMARY KEY,
    Type            NVARCHAR(200)    NOT NULL,
    Payload         NVARCHAR(MAX)    NOT NULL,
    OccurredAtUtc   DATETIME2        NOT NULL CONSTRAINT DF_OutboxMessages_OccurredAtUtc DEFAULT (SYSUTCDATETIME()),
    ProcessedAtUtc  DATETIME2        NULL
);
