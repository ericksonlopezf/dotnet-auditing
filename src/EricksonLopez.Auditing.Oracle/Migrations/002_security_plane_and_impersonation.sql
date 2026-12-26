-- ─────────────────────────────────────────────────────────────────────────────
-- EricksonLopez.Auditing — Oracle Additive Upgrade Migration 002
-- Version: 2.1.0
-- Description:
--   Idempotently adds security plane, organization, impersonation, metadata,
--   and key_id columns, genesis uniqueness index, append-only trigger, and
--   fail-closed VPD policy to an existing 2.0.0 AUDIT_RECORDS table.
-- ─────────────────────────────────────────────────────────────────────────────

DECLARE
    PROCEDURE add_col_if_missing(p_ddl IN VARCHAR2) IS
    BEGIN
        EXECUTE IMMEDIATE p_ddl;
    EXCEPTION
        WHEN OTHERS THEN
            IF SQLCODE != -1430 THEN RAISE; END IF;
    END;

    PROCEDURE create_idx_if_missing(p_ddl IN VARCHAR2) IS
    BEGIN
        EXECUTE IMMEDIATE p_ddl;
    EXCEPTION
        WHEN OTHERS THEN
            IF SQLCODE != -955 THEN RAISE; END IF;
    END;
BEGIN
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("KEY_ID" VARCHAR2(128) NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("EXECUTION_PLANE" NUMBER(3) DEFAULT 0 NOT NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("ORGANIZATION_ID" VARCHAR2(128) NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("SECURITY_CLASSIFICATION" NUMBER(3) DEFAULT 0 NOT NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("IMPERSONATOR_TYPE" NUMBER(3) NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("IMPERSONATOR_ID" VARCHAR2(128) NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("IMPERSONATOR_NAME" VARCHAR2(256) NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("IMPERSONATION_JUSTIFICATION" VARCHAR2(1024) NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("IMPERSONATION_TICKET" VARCHAR2(128) NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("IMPERSONATION_SESSION_ID" VARCHAR2(128) NULL)');
    add_col_if_missing('ALTER TABLE "AUDIT_RECORDS" ADD ("METADATA_JSON" CLOB NULL)');

    create_idx_if_missing('CREATE INDEX "IX_AUD_REC_ORG" ON "AUDIT_RECORDS" ("TENANT_ID", "ORGANIZATION_ID", "OCCURRED_AT" DESC)');
    create_idx_if_missing('CREATE INDEX "IX_AUD_REC_CLASS" ON "AUDIT_RECORDS" ("TENANT_ID", "SECURITY_CLASSIFICATION", "OCCURRED_AT" DESC)');
    create_idx_if_missing('CREATE UNIQUE INDEX "IX_AUD_GENESIS" ON "AUDIT_RECORDS" (CASE WHEN "PREVIOUS_HASH" IS NULL AND "INTEGRITY_HASH" IS NOT NULL THEN "TENANT_ID" ELSE NULL END)');
END;
/

CREATE OR REPLACE TRIGGER "TR_AUDIT_RECORDS_APPEND_ONLY"
BEFORE UPDATE OR DELETE ON "AUDIT_RECORDS"
FOR EACH ROW
BEGIN
    RAISE_APPLICATION_ERROR(-20001, 'AUDIT_RECORDS is append-only; UPDATE and DELETE operations are prohibited.');
END;
/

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
            NULL;
        ELSE
            RAISE;
        END IF;
END;
/
