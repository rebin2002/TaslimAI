using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Taslim.Api.Persistence.Migrations;

[DbContext(typeof(TaslimDbContext))]
[Migration("20261130063500_EnforceCreditAllocationIntegrity")]
public sealed class EnforceCreditAllocationIntegrity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            -- One write per participating resource and transaction prevents write skew even
            -- under REPEATABLE READ. The ledger and entitlement rows remain append-only.
            CREATE TABLE "CreditAllocationEntryChecks" (
                "EntryId" uuid PRIMARY KEY REFERENCES "CreditLedgerEntries" ("Id") ON DELETE CASCADE,
                "TransactionId" xid8 NOT NULL
            );
            CREATE TABLE "CreditAllocationEntitlementChecks" (
                "EntitlementId" uuid PRIMARY KEY REFERENCES "CreditEntitlements" ("Id") ON DELETE CASCADE,
                "TransactionId" xid8 NOT NULL
            );

            CREATE FUNCTION taslim_lock_allocation_entitlement(entitlement_id uuid) RETURNS void
            LANGUAGE sql VOLATILE AS $body$
                INSERT INTO "CreditAllocationEntitlementChecks" AS guard ("EntitlementId", "TransactionId")
                SELECT "Id", pg_current_xact_id() FROM "CreditEntitlements" WHERE "Id" = entitlement_id
                ON CONFLICT ("EntitlementId") DO UPDATE SET "TransactionId" = EXCLUDED."TransactionId"
                WHERE guard."TransactionId" <> EXCLUDED."TransactionId";
            $body$;

            CREATE FUNCTION taslim_check_credit_allocation(entry_id uuid, require_parts boolean) RETURNS void
            LANGUAGE plpgsql AS $body$
            DECLARE
                movement "CreditLedgerEntries"%ROWTYPE;
                entitlement_id uuid;
                part_count bigint;
                part_total numeric;
                compatible_parts boolean;
            BEGIN
                INSERT INTO "CreditAllocationEntryChecks" AS guard ("EntryId", "TransactionId")
                SELECT "Id", pg_current_xact_id() FROM "CreditLedgerEntries" WHERE "Id" = entry_id
                ON CONFLICT ("EntryId") DO UPDATE SET "TransactionId" = EXCLUDED."TransactionId"
                WHERE guard."TransactionId" <> EXCLUDED."TransactionId";
                SELECT * INTO movement FROM "CreditLedgerEntries" WHERE "Id" = entry_id;
                IF NOT FOUND THEN RETURN; END IF;

                FOR entitlement_id IN
                    SELECT "CreditEntitlementId" FROM "CreditLedgerAllocations"
                    WHERE "CreditLedgerEntryId" = entry_id ORDER BY "CreditEntitlementId"
                LOOP
                    PERFORM taslim_lock_allocation_entitlement(entitlement_id);
                END LOOP;

                SELECT count(*), sum(a."Amount"),
                       bool_and(e."WorkspaceId" = movement."WorkspaceId"
                                AND (a."Amount" > 0) = (movement."Amount" > 0))
                INTO part_count, part_total, compatible_parts
                FROM "CreditLedgerAllocations" a JOIN "CreditEntitlements" e ON e."Id" = a."CreditEntitlementId"
                WHERE a."CreditLedgerEntryId" = entry_id;

                IF part_count = 0 AND NOT require_parts THEN RETURN; END IF;
                IF part_count = 0 OR movement."CreditEntitlementId" IS NOT NULL
                   OR NOT compatible_parts OR part_total <> movement."Amount" THEN
                    RAISE EXCEPTION USING ERRCODE = '23514', CONSTRAINT = 'CK_CreditLedgerAllocations_Integrity',
                        MESSAGE = 'Split allocations must belong to the same workspace, match the movement sign and sum to its amount.';
                END IF;
            END;
            $body$;

            CREATE FUNCTION taslim_validate_credit_allocations() RETURNS trigger
            LANGUAGE plpgsql AS $body$
            BEGIN
                IF TG_TABLE_NAME = 'CreditLedgerAllocations' THEN
                    IF TG_OP <> 'INSERT' THEN
                        PERFORM taslim_check_credit_allocation(OLD."CreditLedgerEntryId", true);
                    END IF;
                    IF TG_OP = 'INSERT' OR (TG_OP = 'UPDATE' AND NEW."CreditLedgerEntryId" <> OLD."CreditLedgerEntryId") THEN
                        PERFORM taslim_check_credit_allocation(NEW."CreditLedgerEntryId", true);
                    END IF;
                ELSIF TG_TABLE_NAME = 'CreditLedgerEntries' THEN
                    PERFORM taslim_check_credit_allocation(NEW."Id", false);
                ELSE
                    -- Entry validation takes entry guards before entitlement guards.
                    -- Holding this entitlement guard alone already excludes any
                    -- competing validation that could attach an incompatible movement.
                    PERFORM taslim_lock_allocation_entitlement(NEW."Id");
                    IF EXISTS (
                        SELECT 1 FROM "CreditLedgerAllocations" a
                        JOIN "CreditLedgerEntries" m ON m."Id" = a."CreditLedgerEntryId"
                        JOIN "CreditEntitlements" e ON e."Id" = a."CreditEntitlementId"
                        WHERE e."Id" = NEW."Id" AND e."WorkspaceId" <> m."WorkspaceId"
                    ) THEN
                        RAISE EXCEPTION USING ERRCODE = '23514', CONSTRAINT = 'CK_CreditLedgerAllocations_Integrity',
                            MESSAGE = 'An allocated entitlement must belong to the same workspace as its movements.';
                    END IF;
                END IF;
                RETURN NULL;
            END;
            $body$;

            -- Bind unqualified object references to this migration's schema, including on
            -- connections that use another search path or have temporary tables.
            DO $pin$
            DECLARE target_schema name := current_schema();
            BEGIN
                EXECUTE format('ALTER FUNCTION %I.taslim_lock_allocation_entitlement(uuid) SET search_path TO pg_catalog, %I, pg_temp', target_schema, target_schema);
                EXECUTE format('ALTER FUNCTION %I.taslim_check_credit_allocation(uuid, boolean) SET search_path TO pg_catalog, %I, pg_temp', target_schema, target_schema);
                EXECUTE format('ALTER FUNCTION %I.taslim_validate_credit_allocations() SET search_path TO pg_catalog, %I, pg_temp', target_schema, target_schema);
            END;
            $pin$;

            CREATE CONSTRAINT TRIGGER "CheckSplitAllocation"
              AFTER INSERT OR UPDATE OR DELETE ON "CreditLedgerAllocations"
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION taslim_validate_credit_allocations();
            CREATE CONSTRAINT TRIGGER "CheckAllocatedMovement"
              AFTER UPDATE OF "Amount", "WorkspaceId", "CreditEntitlementId" ON "CreditLedgerEntries"
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
              WHEN (OLD."Amount" IS DISTINCT FROM NEW."Amount" OR OLD."WorkspaceId" IS DISTINCT FROM NEW."WorkspaceId"
                    OR OLD."CreditEntitlementId" IS DISTINCT FROM NEW."CreditEntitlementId")
              EXECUTE FUNCTION taslim_validate_credit_allocations();
            CREATE CONSTRAINT TRIGGER "CheckAllocatedEntitlement"
              AFTER UPDATE OF "WorkspaceId" ON "CreditEntitlements"
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
              WHEN (OLD."WorkspaceId" IS DISTINCT FROM NEW."WorkspaceId")
              EXECUTE FUNCTION taslim_validate_credit_allocations();

            -- Creating all three triggers first holds their DDL locks through this
            -- validation and commit. Only movements with recorded splits participate.
            DO $preflight$
            BEGIN
                IF EXISTS (
                    SELECT 1 FROM "CreditLedgerAllocations" a
                    JOIN "CreditLedgerEntries" m ON m."Id" = a."CreditLedgerEntryId"
                    JOIN "CreditEntitlements" e ON e."Id" = a."CreditEntitlementId"
                    GROUP BY m."Id"
                    HAVING m."CreditEntitlementId" IS NOT NULL OR sum(a."Amount") <> m."Amount"
                        OR NOT bool_and(e."WorkspaceId" = m."WorkspaceId"
                                        AND (a."Amount" > 0) = (m."Amount" > 0))
                ) THEN
                    RAISE EXCEPTION USING ERRCODE = '23514', CONSTRAINT = 'CK_CreditLedgerAllocations_Integrity',
                        MESSAGE = 'Existing split allocations failed validation. Review their recorded attribution before retrying.';
                END IF;
            END;
            $preflight$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER "CheckSplitAllocation" ON "CreditLedgerAllocations";
            DROP TRIGGER "CheckAllocatedMovement" ON "CreditLedgerEntries";
            DROP TRIGGER "CheckAllocatedEntitlement" ON "CreditEntitlements";
            DROP FUNCTION taslim_validate_credit_allocations();
            DROP FUNCTION taslim_check_credit_allocation(uuid, boolean);
            DROP FUNCTION taslim_lock_allocation_entitlement(uuid);
            DROP TABLE "CreditAllocationEntryChecks", "CreditAllocationEntitlementChecks";
            """);
    }
}
