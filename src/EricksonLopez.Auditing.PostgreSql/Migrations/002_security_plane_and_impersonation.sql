-- ─────────────────────────────────────────────────────────────────────────────
-- EricksonLopez.Auditing — PostgreSQL Schema Migration 002
-- Version: 3.1.0
-- Description:
--   Adds multi-plane security context (execution_plane, organization_id),
--   emergency/privileged classification (security_classification),
--   delegated support impersonation evidence columns, and sanitized metadata JSONB.
--   Idempotent: safe to run repeatedly on partitioned audit.records tables.
-- ─────────────────────────────────────────────────────────────────────────────

BEGIN;

-- Upgrade legacy INET ip_address column to VARCHAR(45) so single-host IPs do not get '/32' or '/128' appended
DO $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM information_schema.columns
        WHERE table_schema = 'audit'
          AND table_name = 'records'
          AND column_name = 'ip_address'
          AND data_type = 'inet'
    ) THEN
        ALTER TABLE audit.records
            ALTER COLUMN ip_address TYPE VARCHAR(45) USING host(ip_address);
    END IF;
END $$;

ALTER TABLE audit.records
    ADD COLUMN IF NOT EXISTS key_id                      TEXT,
    ADD COLUMN IF NOT EXISTS execution_plane             SMALLINT NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS organization_id             TEXT,
    ADD COLUMN IF NOT EXISTS security_classification     SMALLINT NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS impersonator_type           SMALLINT,
    ADD COLUMN IF NOT EXISTS impersonator_id             TEXT,
    ADD COLUMN IF NOT EXISTS impersonator_name           TEXT,
    ADD COLUMN IF NOT EXISTS impersonation_justification TEXT,
    ADD COLUMN IF NOT EXISTS impersonation_ticket        TEXT,
    ADD COLUMN IF NOT EXISTS impersonation_session_id    TEXT,
    ADD COLUMN IF NOT EXISTS metadata                    JSONB;

CREATE TABLE IF NOT EXISTS audit.chain_links (
    tenant_id     TEXT NOT NULL,
    previous_hash TEXT NULL,
    record_id     UUID NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ix_audit_chain_links_prev
    ON audit.chain_links (tenant_id, previous_hash)
    WHERE previous_hash IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ix_audit_chain_links_genesis
    ON audit.chain_links (tenant_id)
    WHERE previous_hash IS NULL;

CREATE OR REPLACE FUNCTION audit.fn_enforce_chain_link()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF NEW.integrity_hash IS NOT NULL THEN
        INSERT INTO audit.chain_links (tenant_id, previous_hash, record_id)
        VALUES (NEW.tenant_id, NEW.previous_hash, NEW.id);
    END IF;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS tr_audit_records_enforce_chain_link ON audit.records;
CREATE TRIGGER tr_audit_records_enforce_chain_link
    BEFORE INSERT ON audit.records
    FOR EACH ROW
    EXECUTE FUNCTION audit.fn_enforce_chain_link();

CREATE OR REPLACE FUNCTION audit.fn_deny_mutation()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'Audit records are immutable and append-only (% is forbidden on audit.records).', TG_OP
        USING ERRCODE = '42501';
END;
$$;

DROP TRIGGER IF EXISTS tr_audit_records_append_only ON audit.records;
CREATE TRIGGER tr_audit_records_append_only
    BEFORE UPDATE OR DELETE ON audit.records
    FOR EACH ROW
    EXECUTE FUNCTION audit.fn_deny_mutation();

-- Upgrade subject_encryption_keys if provisioned prior to v3.1 tenant_id scoping
DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM information_schema.tables
        WHERE table_schema = 'audit' AND table_name = 'subject_encryption_keys'
    ) THEN
        IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_schema = 'audit' AND table_name = 'subject_encryption_keys' AND column_name = 'tenant_id'
        ) THEN
            ALTER TABLE audit.subject_encryption_keys ADD COLUMN tenant_id TEXT NOT NULL DEFAULT '_default';
            ALTER TABLE audit.subject_encryption_keys DROP CONSTRAINT IF EXISTS subject_encryption_keys_pkey;
            ALTER TABLE audit.subject_encryption_keys ADD PRIMARY KEY (tenant_id, subject_id);
        END IF;

        ALTER TABLE audit.subject_encryption_keys ENABLE ROW LEVEL SECURITY;
        ALTER TABLE audit.subject_encryption_keys FORCE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS audit_subject_keys_tenant_isolation ON audit.subject_encryption_keys;
        CREATE POLICY audit_subject_keys_tenant_isolation
            ON audit.subject_encryption_keys
            FOR ALL
            USING (tenant_id = current_setting('audit.tenant_id', true))
            WITH CHECK (tenant_id = current_setting('audit.tenant_id', true));
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS ix_audit_records_plane_occurred
    ON audit.records (tenant_id, execution_plane, occurred_at DESC);

CREATE INDEX IF NOT EXISTS ix_audit_records_organization
    ON audit.records (tenant_id, organization_id, occurred_at DESC)
    WHERE organization_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_audit_records_impersonator
    ON audit.records (impersonator_id, occurred_at DESC)
    WHERE impersonator_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_audit_records_security_classification
    ON audit.records (security_classification, occurred_at DESC)
    WHERE security_classification > 0;

COMMIT;
