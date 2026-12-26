-- ─────────────────────────────────────────────────────────────────────────────
-- EricksonLopez.Auditing — SQLite Schema Migration
-- Version: 2.0.0
-- Description:
--   Creates the audit_records table and indexes for fast tenant/time queries.
-- ─────────────────────────────────────────────────────────────────────────────

CREATE TABLE IF NOT EXISTS audit_records (
    id              TEXT    NOT NULL,
    occurred_at     TEXT    NOT NULL,
    tenant_id       TEXT    NOT NULL,
    source          TEXT    NOT NULL,

    actor_type      INTEGER NOT NULL,
    actor_id        TEXT    NOT NULL,
    actor_name      TEXT    NULL,

    action_code     TEXT    NOT NULL,

    resource_type   TEXT    NOT NULL,
    resource_id     TEXT    NOT NULL,
    aggregate_type  TEXT    NULL,
    aggregate_id    TEXT    NULL,

    outcome         INTEGER NOT NULL,
    error_code      TEXT    NULL,

    correlation_id  TEXT    NULL,
    causation_id    TEXT    NULL,
    request_id      TEXT    NULL,
    ip_address      TEXT    NULL,
    user_agent      TEXT    NULL,
    idempotency_key TEXT    NULL,

    execution_plane             INTEGER NOT NULL DEFAULT 0,
    organization_id             TEXT    NULL,
    security_classification     INTEGER NOT NULL DEFAULT 0,
    impersonator_type           INTEGER NULL,
    impersonator_id             TEXT    NULL,
    impersonator_name           TEXT    NULL,
    impersonation_justification TEXT    NULL,
    impersonation_ticket        TEXT    NULL,
    impersonation_session_id    TEXT    NULL,
    metadata                    TEXT    NULL,

    changes         TEXT    NULL,

    integrity_hash  TEXT    NULL,
    previous_hash   TEXT    NULL,
    key_id          TEXT    NULL,

    PRIMARY KEY (occurred_at ASC, id ASC)
);

CREATE INDEX IF NOT EXISTS ix_audit_records_tenant_occurred
    ON audit_records (tenant_id, occurred_at DESC);

CREATE INDEX IF NOT EXISTS ix_audit_records_actor
    ON audit_records (tenant_id, actor_id, occurred_at DESC);

CREATE INDEX IF NOT EXISTS ix_audit_records_resource
    ON audit_records (tenant_id, resource_type, resource_id, occurred_at DESC);

CREATE INDEX IF NOT EXISTS ix_audit_records_correlation
    ON audit_records (correlation_id)
    WHERE correlation_id IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ix_audit_chain
    ON audit_records (tenant_id, previous_hash)
    WHERE previous_hash IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ix_audit_genesis
    ON audit_records (tenant_id)
    WHERE previous_hash IS NULL AND integrity_hash IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_audit_records_plane
    ON audit_records (tenant_id, execution_plane, occurred_at DESC);

CREATE INDEX IF NOT EXISTS ix_audit_records_organization
    ON audit_records (tenant_id, organization_id, occurred_at DESC)
    WHERE organization_id IS NOT NULL;

CREATE TRIGGER IF NOT EXISTS tr_audit_records_no_update
BEFORE UPDATE ON audit_records
BEGIN
    SELECT RAISE(ABORT, 'Audit records are immutable and append-only.');
END;

CREATE TRIGGER IF NOT EXISTS tr_audit_records_no_delete
BEFORE DELETE ON audit_records
BEGIN
    SELECT RAISE(ABORT, 'Audit records are immutable and append-only.');
END;
