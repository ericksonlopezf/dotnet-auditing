-- ─────────────────────────────────────────────────────────────────────────────
-- EricksonLopez.Auditing — MySQL 8.0+ / MariaDB 10.5+ Schema Migration
-- Version: 2.0.0
-- Description:
--   Creates the audit_records table and indexes optimized for tenant-scoped queries.
-- ─────────────────────────────────────────────────────────────────────────────

CREATE TABLE IF NOT EXISTS `audit_records` (
    `id`              VARCHAR(36) COLLATE utf8mb4_bin NOT NULL,
    `occurred_at`     DATETIME(6)     NOT NULL,
    `tenant_id`       VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
    `source`          VARCHAR(128)    NOT NULL,

    `actor_type`      TINYINT UNSIGNED NOT NULL,
    `actor_id`        VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
    `actor_name`      VARCHAR(256)    NULL,

    `action_code`     VARCHAR(128)    NOT NULL,

    `resource_type`   VARCHAR(128)    NOT NULL,
    `resource_id`     VARCHAR(128)    NOT NULL,
    `aggregate_type`  VARCHAR(128)    NULL,
    `aggregate_id`    VARCHAR(128)    NULL,

    `outcome`         TINYINT UNSIGNED NOT NULL,
    `error_code`      VARCHAR(128)    NULL,

    `correlation_id`  VARCHAR(128) COLLATE utf8mb4_bin NULL,
    `causation_id`    VARCHAR(128)    NULL,
    `request_id`      VARCHAR(128)    NULL,
    `ip_address`      VARCHAR(45)     NULL,
    `user_agent`      VARCHAR(512)    NULL,
    `idempotency_key` VARCHAR(128) COLLATE utf8mb4_bin NULL,

    `execution_plane`             TINYINT UNSIGNED NOT NULL DEFAULT 0,
    `organization_id`             VARCHAR(128) COLLATE utf8mb4_bin NULL,
    `security_classification`     TINYINT UNSIGNED NOT NULL DEFAULT 0,
    `impersonator_type`           TINYINT UNSIGNED NULL,
    `impersonator_id`             VARCHAR(128) COLLATE utf8mb4_bin NULL,
    `impersonator_name`           VARCHAR(256)    NULL,
    `impersonation_justification` VARCHAR(512)    NULL,
    `impersonation_ticket`        VARCHAR(128)    NULL,
    `impersonation_session_id`    VARCHAR(128)    NULL,
    `metadata`                    JSON            NULL,

    `changes`         JSON            NULL,

    `integrity_hash`  VARCHAR(128) COLLATE utf8mb4_bin NULL,
    `previous_hash`   VARCHAR(128) COLLATE utf8mb4_bin NULL,
    `key_id`          VARCHAR(128) COLLATE utf8mb4_bin NULL,
    `genesis_tenant`  VARCHAR(128) COLLATE utf8mb4_bin GENERATED ALWAYS AS (
        CASE WHEN `previous_hash` IS NULL AND `integrity_hash` IS NOT NULL THEN `tenant_id` ELSE NULL END
    ) STORED,

    PRIMARY KEY (`occurred_at`, `id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- ── Indexes ───────────────────────────────────────────────────────────────────

CREATE INDEX `ix_audit_records_tenant_occurred`
    ON `audit_records` (`tenant_id`, `occurred_at` DESC);

CREATE INDEX `ix_audit_records_actor`
    ON `audit_records` (`tenant_id`, `actor_id`, `occurred_at` DESC);

CREATE INDEX `ix_audit_records_resource`
    ON `audit_records` (`tenant_id`, `resource_type`, `resource_id`, `occurred_at` DESC);

CREATE INDEX `ix_audit_records_correlation`
    ON `audit_records` (`correlation_id`);

CREATE INDEX `ix_audit_records_plane`
    ON `audit_records` (`tenant_id`, `execution_plane`, `occurred_at` DESC);

CREATE INDEX `ix_audit_records_organization`
    ON `audit_records` (`tenant_id`, `organization_id`, `occurred_at` DESC);

CREATE UNIQUE INDEX `ix_audit_chain`
    ON `audit_records` (`tenant_id`, `previous_hash`);

CREATE UNIQUE INDEX `ix_audit_genesis`
    ON `audit_records` (`genesis_tenant`);

-- ── Append-Only Immutability Triggers ─────────────────────────────────────────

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
