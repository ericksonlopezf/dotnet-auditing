-- ─────────────────────────────────────────────────────────────────────────────
-- EricksonLopez.Auditing — MySQL 8.0+ / MariaDB 10.5+ Schema Migration 002
-- Version: 3.1.0
-- Description:
--   Enforces binary (case-sensitive) collation on tenant_id and identifiers,
--   adds multi-plane security context, impersonation, key_id, metadata,
--   genesis uniqueness enforcement, and append-only immutability triggers.
-- ─────────────────────────────────────────────────────────────────────────────

ALTER TABLE `audit_records`
    MODIFY COLUMN `id` VARCHAR(36) COLLATE utf8mb4_bin NOT NULL,
    MODIFY COLUMN `tenant_id` VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
    MODIFY COLUMN `actor_id` VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
    MODIFY COLUMN `correlation_id` VARCHAR(128) COLLATE utf8mb4_bin NULL,
    MODIFY COLUMN `idempotency_key` VARCHAR(128) COLLATE utf8mb4_bin NULL,
    MODIFY COLUMN `integrity_hash` VARCHAR(128) COLLATE utf8mb4_bin NULL,
    MODIFY COLUMN `previous_hash` VARCHAR(128) COLLATE utf8mb4_bin NULL,
    ADD COLUMN `execution_plane` TINYINT UNSIGNED NOT NULL DEFAULT 0,
    ADD COLUMN `organization_id` VARCHAR(128) COLLATE utf8mb4_bin NULL,
    ADD COLUMN `security_classification` TINYINT UNSIGNED NOT NULL DEFAULT 0,
    ADD COLUMN `impersonator_type` TINYINT UNSIGNED NULL,
    ADD COLUMN `impersonator_id` VARCHAR(128) COLLATE utf8mb4_bin NULL,
    ADD COLUMN `impersonator_name` VARCHAR(256) NULL,
    ADD COLUMN `impersonation_justification` VARCHAR(512) NULL,
    ADD COLUMN `impersonation_ticket` VARCHAR(128) NULL,
    ADD COLUMN `impersonation_session_id` VARCHAR(128) NULL,
    ADD COLUMN `metadata` JSON NULL,
    ADD COLUMN `key_id` VARCHAR(128) COLLATE utf8mb4_bin NULL,
    ADD COLUMN `genesis_tenant` VARCHAR(128) COLLATE utf8mb4_bin GENERATED ALWAYS AS (
        CASE WHEN `previous_hash` IS NULL AND `integrity_hash` IS NOT NULL THEN `tenant_id` ELSE NULL END
    ) STORED;

CREATE INDEX `ix_audit_records_plane`
    ON `audit_records` (`tenant_id`, `execution_plane`, `occurred_at` DESC);

CREATE INDEX `ix_audit_records_organization`
    ON `audit_records` (`tenant_id`, `organization_id`, `occurred_at` DESC);

CREATE UNIQUE INDEX `ix_audit_genesis`
    ON `audit_records` (`genesis_tenant`);

DROP TRIGGER IF EXISTS `tr_audit_records_no_update`;
CREATE TRIGGER `tr_audit_records_no_update`
BEFORE UPDATE ON `audit_records`
FOR EACH ROW
SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Audit records are immutable and append-only.';

DROP TRIGGER IF EXISTS `tr_audit_records_no_delete`;
CREATE TRIGGER `tr_audit_records_no_delete`
BEFORE DELETE ON `audit_records`
FOR EACH ROW
SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Audit records are immutable and append-only.';
