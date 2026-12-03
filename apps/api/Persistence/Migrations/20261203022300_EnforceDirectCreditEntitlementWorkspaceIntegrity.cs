using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Taslim.Api.Persistence.Migrations;

[DbContext(typeof(TaslimDbContext))]
[Migration("20261203022300_EnforceDirectCreditEntitlementWorkspaceIntegrity")]
public sealed class EnforceDirectCreditEntitlementWorkspaceIntegrity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION taslim_validate_direct_credit_entitlement_workspace() RETURNS trigger
            LANGUAGE plpgsql AS $body$
            DECLARE
                movement_entitlement_id uuid;
                movement_workspace uuid;
                entitlement_workspace uuid;
            BEGIN
                IF TG_TABLE_NAME = 'CreditLedgerEntries' THEN
                    SELECT "CreditEntitlementId", "WorkspaceId"
                    INTO movement_entitlement_id, movement_workspace
                    FROM "CreditLedgerEntries"
                    WHERE "Id" = NEW."Id";
                    IF NOT FOUND OR movement_entitlement_id IS NULL THEN RETURN NULL; END IF;
                    PERFORM taslim_lock_allocation_entitlement(movement_entitlement_id);
                    SELECT "WorkspaceId" INTO entitlement_workspace
                    FROM "CreditEntitlements"
                    WHERE "Id" = movement_entitlement_id;
                    IF NOT FOUND OR entitlement_workspace <> movement_workspace THEN
                        RAISE EXCEPTION USING ERRCODE = '23514', CONSTRAINT = 'CK_CreditLedgerEntries_EntitlementWorkspace',
                            MESSAGE = 'A direct credit entitlement attribution must belong to the same workspace as its movement.';
                    END IF;
                ELSIF TG_TABLE_NAME = 'CreditEntitlements' THEN
                    SELECT "WorkspaceId" INTO entitlement_workspace
                    FROM "CreditEntitlements"
                    WHERE "Id" = NEW."Id";
                    IF NOT FOUND THEN RETURN NULL; END IF;
                    PERFORM taslim_lock_allocation_entitlement(NEW."Id");
                    IF EXISTS (
                        SELECT 1
                        FROM "CreditLedgerEntries" AS movement
                        WHERE movement."CreditEntitlementId" = NEW."Id"
                          AND movement."WorkspaceId" <> entitlement_workspace
                    ) THEN
                        RAISE EXCEPTION USING ERRCODE = '23514', CONSTRAINT = 'CK_CreditLedgerEntries_EntitlementWorkspace',
                            MESSAGE = 'A referenced entitlement cannot move to a different workspace from its direct ledger movements.';
                    END IF;
                END IF;
                RETURN NULL;
            END;
            $body$;

            -- Reuse the existing entitlement guard so attaching a direct movement
            -- and moving its entitlement cannot race past the deferred checks.
            DO $pin$
            DECLARE target_schema name := current_schema();
            BEGIN
                EXECUTE format(
                    'ALTER FUNCTION %I.taslim_validate_direct_credit_entitlement_workspace() SET search_path TO pg_catalog, %I, pg_temp',
                    target_schema, target_schema);
            END;
            $pin$;

            CREATE CONSTRAINT TRIGGER "CheckDirectCreditEntitlementWorkspaceInsert"
              AFTER INSERT ON "CreditLedgerEntries"
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
              EXECUTE FUNCTION taslim_validate_direct_credit_entitlement_workspace();
            CREATE CONSTRAINT TRIGGER "CheckDirectCreditEntitlementWorkspaceUpdate"
              AFTER UPDATE OF "CreditEntitlementId", "WorkspaceId" ON "CreditLedgerEntries"
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
              WHEN (OLD."CreditEntitlementId" IS DISTINCT FROM NEW."CreditEntitlementId"
                    OR OLD."WorkspaceId" IS DISTINCT FROM NEW."WorkspaceId")
              EXECUTE FUNCTION taslim_validate_direct_credit_entitlement_workspace();
            CREATE CONSTRAINT TRIGGER "CheckDirectCreditEntitlementWorkspaceMove"
              AFTER UPDATE OF "WorkspaceId" ON "CreditEntitlements"
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
              WHEN (OLD."WorkspaceId" IS DISTINCT FROM NEW."WorkspaceId")
              EXECUTE FUNCTION taslim_validate_direct_credit_entitlement_workspace();

            -- Do not infer or repair historic ownership. Creating both direct
            -- movement and entitlement triggers first holds their DDL locks
            -- through this preflight and commit, preventing a concurrent write
            -- from slipping between the validation and guard installation.
            DO $preflight$
            BEGIN
                IF EXISTS (
                    SELECT 1
                    FROM "CreditLedgerEntries" AS movement
                    JOIN "CreditEntitlements" AS entitlement
                      ON entitlement."Id" = movement."CreditEntitlementId"
                    WHERE movement."CreditEntitlementId" IS NOT NULL
                      AND entitlement."WorkspaceId" <> movement."WorkspaceId"
                ) THEN
                    RAISE EXCEPTION USING ERRCODE = '23514', CONSTRAINT = 'CK_CreditLedgerEntries_EntitlementWorkspace',
                        MESSAGE = 'Existing direct credit entitlement attribution crosses workspace boundaries.';
                END IF;
            END;
            $preflight$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER "CheckDirectCreditEntitlementWorkspaceInsert" ON "CreditLedgerEntries";
            DROP TRIGGER "CheckDirectCreditEntitlementWorkspaceUpdate" ON "CreditLedgerEntries";
            DROP TRIGGER "CheckDirectCreditEntitlementWorkspaceMove" ON "CreditEntitlements";
            DROP FUNCTION taslim_validate_direct_credit_entitlement_workspace();
            """);
    }
}
