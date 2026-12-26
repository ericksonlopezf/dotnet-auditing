-- ─────────────────────────────────────────────────────────────────────────────
-- EricksonLopez.Auditing — Microsoft SQL Server Schema Migration 002
-- Version: 3.1.0
-- Description:
--   Adds multi-plane security context (execution_plane, organization_id),
--   security classification, delegated impersonation columns, key_id, metadata,
--   canonical UUIDv7 id_sort ordering, genesis uniqueness index, and append-only trigger.
-- ─────────────────────────────────────────────────────────────────────────────

IF COL_LENGTH(N'[audit].[records]', N'key_id') IS NULL
    ALTER TABLE [audit].[records] ADD [key_id] NVARCHAR(128) NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'execution_plane') IS NULL
    ALTER TABLE [audit].[records] ADD [execution_plane] TINYINT NOT NULL CONSTRAINT [DF_audit_records_execution_plane] DEFAULT 0;
GO

IF COL_LENGTH(N'[audit].[records]', N'organization_id') IS NULL
    ALTER TABLE [audit].[records] ADD [organization_id] NVARCHAR(128) NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'security_classification') IS NULL
    ALTER TABLE [audit].[records] ADD [security_classification] TINYINT NOT NULL CONSTRAINT [DF_audit_records_security_classification] DEFAULT 0;
GO

IF COL_LENGTH(N'[audit].[records]', N'impersonator_type') IS NULL
    ALTER TABLE [audit].[records] ADD [impersonator_type] TINYINT NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'impersonator_id') IS NULL
    ALTER TABLE [audit].[records] ADD [impersonator_id] NVARCHAR(128) NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'impersonator_name') IS NULL
    ALTER TABLE [audit].[records] ADD [impersonator_name] NVARCHAR(256) NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'impersonation_justification') IS NULL
    ALTER TABLE [audit].[records] ADD [impersonation_justification] NVARCHAR(512) NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'impersonation_ticket') IS NULL
    ALTER TABLE [audit].[records] ADD [impersonation_ticket] NVARCHAR(128) NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'impersonation_session_id') IS NULL
    ALTER TABLE [audit].[records] ADD [impersonation_session_id] NVARCHAR(128) NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'metadata') IS NULL
    ALTER TABLE [audit].[records] ADD [metadata] NVARCHAR(MAX) NULL;
GO

IF COL_LENGTH(N'[audit].[records]', N'id_sort') IS NULL
    ALTER TABLE [audit].[records] ADD [id_sort] AS CONVERT(CHAR(36), [id]) PERSISTED;
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = N'IX_audit_records_genesis' AND object_id = OBJECT_ID(N'[audit].[records]'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [IX_audit_records_genesis]
        ON [audit].[records] ([tenant_id] ASC)
        WHERE [previous_hash] IS NULL AND [integrity_hash] IS NOT NULL;
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = N'IX_audit_records_plane' AND object_id = OBJECT_ID(N'[audit].[records]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_audit_records_plane]
        ON [audit].[records] ([tenant_id] ASC, [execution_plane] ASC, [occurred_at] DESC);
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = N'IX_audit_records_organization' AND object_id = OBJECT_ID(N'[audit].[records]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_audit_records_organization]
        ON [audit].[records] ([tenant_id] ASC, [organization_id] ASC, [occurred_at] DESC)
        WHERE [organization_id] IS NOT NULL;
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = N'IX_audit_records_impersonator' AND object_id = OBJECT_ID(N'[audit].[records]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_audit_records_impersonator]
        ON [audit].[records] ([impersonator_id] ASC, [occurred_at] DESC)
        WHERE [impersonator_id] IS NOT NULL;
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = N'IX_audit_records_security_classification' AND object_id = OBJECT_ID(N'[audit].[records]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_audit_records_security_classification]
        ON [audit].[records] ([security_classification] ASC, [occurred_at] DESC)
        WHERE [security_classification] > 0;
END
GO

IF OBJECT_ID(N'[audit].[TR_audit_records_append_only]', N'TR') IS NULL
BEGIN
    EXEC(N'CREATE TRIGGER [audit].[TR_audit_records_append_only]
    ON [audit].[records]
    AFTER UPDATE, DELETE
    AS
    BEGIN
        SET NOCOUNT ON;
        RAISERROR(N''Audit records are immutable and append-only.'', 16, 1);
        ROLLBACK TRANSACTION;
    END');
END
GO
