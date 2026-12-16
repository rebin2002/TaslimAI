using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Taslim.Api.Persistence.Migrations;

[DbContext(typeof(TaslimDbContext))]
[Migration("20261215200000_AddFreeSpendReservations")]
public sealed class AddFreeSpendReservations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // These tables back the Npgsql ledger directly. A conflicting prior table
        // must fail the migration rather than silently accepting a different shape.
        migrationBuilder.Sql("""
            CREATE TABLE public_free_tier_budget_locks (
                lock_key text PRIMARY KEY
            );

            CREATE TABLE public_free_tier_reservations (
                reservation_id uuid PRIMARY KEY,
                user_id uuid NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
                workspace_id uuid NOT NULL REFERENCES "Workspaces" ("Id") ON DELETE RESTRICT,
                idempotency_key varchar(200) NOT NULL,
                request_fingerprint text NOT NULL,
                state smallint NOT NULL CHECK (state IN (1, 2, 3, 4, 5)),
                capability smallint NOT NULL,
                input_tokens integer NOT NULL,
                max_output_tokens integer NOT NULL,
                estimated_provider_cost_usd numeric NOT NULL CHECK (estimated_provider_cost_usd > 0),
                actual_cost_known boolean NOT NULL DEFAULT false,
                actual_provider_cost_usd numeric NULL,
                provider_outcome smallint NULL,
                dispatch_idempotency_key varchar(200) NULL,
                currency text NOT NULL,
                pricing_version text NOT NULL,
                utc_day date NOT NULL,
                utc_iso_week_start date NOT NULL,
                utc_month_start date NOT NULL,
                created_at_utc timestamp with time zone NOT NULL,
                updated_at_utc timestamp with time zone NOT NULL,
                CONSTRAINT uq_public_free_tier_reservation_idempotency UNIQUE (user_id, workspace_id, idempotency_key),
                CONSTRAINT ck_public_free_tier_reservation_actual_cost CHECK (
                    (actual_cost_known AND actual_provider_cost_usd IS NOT NULL AND state = 4)
                    OR (NOT actual_cost_known AND actual_provider_cost_usd IS NULL AND state <> 4)
                ),
                CONSTRAINT ck_public_free_tier_reservation_actual_nonnegative CHECK (
                    actual_provider_cost_usd IS NULL OR actual_provider_cost_usd >= 0
                ),
                CONSTRAINT ck_public_free_tier_reservation_outcome_state CHECK (
                    (state IN (3, 4) AND provider_outcome IS NOT NULL AND provider_outcome IN (1, 2, 3))
                    OR (state IN (1, 2, 5) AND provider_outcome IS NULL)
                ),
                CONSTRAINT ck_public_free_tier_reservation_dispatch_state CHECK (
                    (state IN (2, 3, 4) AND dispatch_idempotency_key IS NOT NULL)
                    OR (state IN (1, 5) AND dispatch_idempotency_key IS NULL)
                )
            );

            CREATE INDEX ix_public_free_tier_reservations_user_day
                ON public_free_tier_reservations (user_id, utc_day) WHERE state <> 5;
            CREATE INDEX ix_public_free_tier_reservations_user_week
                ON public_free_tier_reservations (user_id, utc_iso_week_start) WHERE state <> 5;
            CREATE INDEX ix_public_free_tier_reservations_workspace_day
                ON public_free_tier_reservations (workspace_id, utc_day) WHERE state <> 5;
            CREATE INDEX ix_public_free_tier_reservations_global_day
                ON public_free_tier_reservations (utc_day) WHERE state <> 5;
            CREATE INDEX ix_public_free_tier_reservations_state
                ON public_free_tier_reservations (state);

            -- Keep every completion key, including an unknown outcome later reconciled with a different key.
            -- Replays can therefore be recognized after the reservation itself has moved to Settled.
            CREATE TABLE public_free_tier_reservation_outcomes (
                outcome_id uuid PRIMARY KEY,
                reservation_id uuid NOT NULL REFERENCES public_free_tier_reservations (reservation_id) ON DELETE RESTRICT,
                idempotency_key varchar(200) NOT NULL,
                outcome_fingerprint text NOT NULL,
                outcome_kind smallint NOT NULL CHECK (outcome_kind IN (1, 2)),
                provider_outcome smallint NULL,
                actual_cost_known boolean NOT NULL DEFAULT false,
                actual_provider_cost_usd numeric NULL,
                created_at_utc timestamp with time zone NOT NULL,
                CONSTRAINT uq_public_free_tier_outcome_idempotency UNIQUE (reservation_id, idempotency_key),
                CONSTRAINT ck_public_free_tier_outcome_payload CHECK (
                    (outcome_kind = 1
                        AND provider_outcome IS NOT NULL
                        AND provider_outcome IN (1, 2, 3)
                        AND (
                            (actual_cost_known AND actual_provider_cost_usd IS NOT NULL)
                            OR (NOT actual_cost_known AND actual_provider_cost_usd IS NULL)
                        ))
                    OR (outcome_kind = 2
                        AND provider_outcome IS NULL
                        AND NOT actual_cost_known
                        AND actual_provider_cost_usd IS NULL)
                ),
                CONSTRAINT ck_public_free_tier_outcome_actual_nonnegative CHECK (
                    actual_provider_cost_usd IS NULL OR actual_provider_cost_usd >= 0
                )
            );

            CREATE INDEX ix_public_free_tier_outcomes_reservation
                ON public_free_tier_reservation_outcomes (reservation_id, created_at_utc);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // A clean environment may rehearse downgrades. Never discard a live
        // reservation, receipt or lock row. The locks last through the drops.
        migrationBuilder.Sql("""
            LOCK TABLE public_free_tier_budget_locks,
                       public_free_tier_reservations,
                       public_free_tier_reservation_outcomes IN ACCESS EXCLUSIVE MODE;
            DO $guard$
            BEGIN
                IF EXISTS (SELECT 1 FROM public_free_tier_budget_locks)
                   OR EXISTS (SELECT 1 FROM public_free_tier_reservations)
                   OR EXISTS (SELECT 1 FROM public_free_tier_reservation_outcomes) THEN
                    RAISE EXCEPTION 'Free spend ledger contains records. Roll back application code only.';
                END IF;
            END
            $guard$;
            DROP TABLE public_free_tier_reservation_outcomes;
            DROP TABLE public_free_tier_reservations;
            DROP TABLE public_free_tier_budget_locks;
            """);
    }
}
