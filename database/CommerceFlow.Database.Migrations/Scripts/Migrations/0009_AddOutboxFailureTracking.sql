ALTER TABLE dbo.OutboxMessages ADD
    FailedAttempts  INT            NOT NULL CONSTRAINT DF_OutboxMessages_FailedAttempts DEFAULT (0),
    LastError       NVARCHAR(2000) NULL;
