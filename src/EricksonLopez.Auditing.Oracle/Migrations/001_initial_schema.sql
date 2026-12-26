-- ─────────────────────────────────────────────────────────────────────────────
-- EricksonLopez.Auditing — Oracle Database 19c / 21c / 23ai Schema Migration
-- Version: 2.1.0
-- Description:
--   Creates the AUDIT_RECORDS table (including security plane, organization,
--   impersonation, metadata, and key rotation columns), composite indexes,
--   append-only enforcement trigger, and fail-closed VPD tenant isolation policy.
-- ─────────────────────────────────────────────────────────────────────────────

CREATE TABLE "AUDIT_RECORDS" (
    "ID"                          VARCHAR2(36)               NOT NULL,
    "OCCURRED_AT"                 TIMESTAMP(7) WITH TIME ZONE NOT NULL,
    "TENANT_ID"                   VARCHAR2(128)              NOT NULL,
    "SOURCE"                      VARCHAR2(128)              NOT NULL,

    "ACTOR_TYPE"                  NUMBER(3)                  NOT NULL,
    "ACTOR_ID"                    VARCHAR2(128)              NOT NULL,
    "ACTOR_NAME"                  VARCHAR2(256)              NULL,

    "ACTION_CODE"                 VARCHAR2(128)              NOT NULL,

    "RESOURCE_TYPE"               VARCHAR2(128)              NOT NULL,
    "RESOURCE_ID"                 VARCHAR2(128)              NOT NULL,
    "AGGREGATE_TYPE"              VARCHAR2(128)              NULL,
    "AGGREGATE_ID"                VARCHAR2(128)              NULL,

    "OUTCOME"                     NUMBER(3)                  NOT NULL,
    "ERROR_CODE"                  VARCHAR2(128)              NULL,

    "CORRELATION_ID"              VARCHAR2(128)              NULL,
    "CAUSATION_ID"                VARCHAR2(128)              NULL,
    "REQUEST_ID"                  VARCHAR2(128)              NULL,
    "IP_ADDRESS"                  VARCHAR2(45)               NULL,
    "USER_AGENT"                  VARCHAR2(512)              NULL,
    "IDEMPOTENCY_KEY"             VARCHAR2(128)              NULL,

    "CHANGES"                     CLOB                       NULL,

    "INTEGRITY_HASH"              VARCHAR2(128)              NULL,
    "PREVIOUS_HASH"               VARCHAR2(128)              NULL,
    "KEY_ID"                      VARCHAR2(128)              NULL,

    "EXECUTION_PLANE"             NUMBER(3) DEFAULT 0        NOT NULL,
    "ORGANIZATION_ID"             VARCHAR2(128)              NULL,
    "SECURITY_CLASSIFICATION"     NUMBER(3) DEFAULT 0        NOT NULL,
    "IMPERSONATOR_TYPE"           NUMBER(3)                  NULL,
    "IMPERSONATOR_ID"             VARCHAR2(128)              NULL,
    "IMPERSONATOR_NAME"           VARCHAR2(256)              NULL,
    "IMPERSONATION_JUSTIFICATION" VARCHAR2(1024)             NULL,
    "IMPERSONATION_TICKET"        VARCHAR2(128)              NULL,
    "IMPERSONATION_SESSION_ID"    VARCHAR2(128)              NULL,
    "METADATA_JSON"               CLOB                       NULL,

    CONSTRAINT "PK_AUDIT_RECORDS" PRIMARY KEY ("ID")
);

-- ── Indexes ───────────────────────────────────────────────────────────────────

CREATE INDEX "IX_AUD_REC_TENANT_OCC"
    ON "AUDIT_RECORDS" ("TENANT_ID", "OCCURRED_AT" DESC);

CREATE INDEX "IX_AUD_REC_ACTOR"
    ON "AUDIT_RECORDS" ("TENANT_ID", "ACTOR_ID", "OCCURRED_AT" DESC);

CREATE INDEX "IX_AUD_REC_RESOURCE"
    ON "AUDIT_RECORDS" ("TENANT_ID", "RESOURCE_TYPE", "RESOURCE_ID", "OCCURRED_AT" DESC);

CREATE INDEX "IX_AUD_REC_CORRELATION"
    ON "AUDIT_RECORDS" ("CORRELATION_ID");

CREATE INDEX "IX_AUD_REC_ORG"
    ON "AUDIT_RECORDS" ("TENANT_ID", "ORGANIZATION_ID", "OCCURRED_AT" DESC);

CREATE INDEX "IX_AUD_REC_CLASS"
    ON "AUDIT_RECORDS" ("TENANT_ID", "SECURITY_CLASSIFICATION", "OCCURRED_AT" DESC);

-- Unique integrity chain index preventing concurrent chain forks while permitting null previous hashes
CREATE UNIQUE INDEX "IX_AUD_CHAIN_NONNULL"
    ON "AUDIT_RECORDS" (
        CASE WHEN "PREVIOUS_HASH" IS NOT NULL THEN "TENANT_ID" ELSE NULL END,
        "PREVIOUS_HASH"
    );

-- Unique genesis index permitting at most one signed genesis record (PREVIOUS_HASH IS NULL) per tenant
CREATE UNIQUE INDEX "IX_AUD_GENESIS"
    ON "AUDIT_RECORDS" (
        CASE WHEN "PREVIOUS_HASH" IS NULL AND "INTEGRITY_HASH" IS NOT NULL THEN "TENANT_ID" ELSE NULL END
    );

-- ── Append-Only Immutability Enforcement ─────────────────────────────────────

CREATE OR REPLACE TRIGGER "TR_AUDIT_RECORDS_APPEND_ONLY"
BEFORE UPDATE OR DELETE ON "AUDIT_RECORDS"
FOR EACH ROW
BEGIN
    RAISE_APPLICATION_ERROR(-20001, 'AUDIT_RECORDS is append-only; UPDATE and DELETE operations are prohibited.');
END;
/

-- ── Fail-Closed Virtual Private Database (VPD) Tenant Isolation ──────────────

CREATE OR REPLACE FUNCTION "FN_AUDIT_VPD_POLICY" (
    p_schema IN VARCHAR2,
    p_table  IN VARCHAR2
) RETURN VARCHAR2
AS
    v_tenant VARCHAR2(128);
BEGIN
    v_tenant := SYS_CONTEXT('USERENV', 'CLIENT_IDENTIFIER');
    IF v_tenant IS NULL OR LENGTH(TRIM(v_tenant)) = 0 THEN
        RETURN '1=0';
    END IF;
    RETURN '"TENANT_ID" = SYS_CONTEXT(''USERENV'', ''CLIENT_IDENTIFIER'')';
END;
/

BEGIN
    DBMS_RLS.ADD_POLICY(
        object_schema   => USER,
        object_name     => 'AUDIT_RECORDS',
        policy_name     => 'AUDIT_TENANT_VPD_POLICY',
        function_schema => USER,
        policy_function => 'FN_AUDIT_VPD_POLICY',
        statement_types => 'SELECT,INSERT,UPDATE,DELETE',
        update_check    => TRUE,
        enable          => TRUE
    );
EXCEPTION
    WHEN OTHERS THEN
        IF SQLCODE = -28101 THEN
            NULL; -- Policy already exists
        ELSE
            RAISE;
        END IF;
END;
/
