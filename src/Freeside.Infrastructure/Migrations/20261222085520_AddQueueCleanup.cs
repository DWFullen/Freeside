using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <summary>
    /// Queue retention (#135). <c>queue_cleanup(batch)</c> is the only code that deletes from the
    /// queue tables. It is owned by <c>freeside_queue_cleanup</c>, which holds DELETE on these
    /// three tables and nothing else, and runs as that role (SECURITY DEFINER). The app may call it
    /// but still can't DELETE. The schedule is fixed in the function, so a caller can only choose
    /// the batch size. See the README's "Background work" section.
    /// </summary>
    public partial class AddQueueCleanup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_completed",
                table: "outbox_messages",
                column: "completed_at",
                filter: "status IN ('Succeeded', 'Dead')");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_completed",
                table: "jobs",
                column: "completed_at",
                filter: "status IN ('Succeeded', 'Dead')");

            migrationBuilder.CreateIndex(
                name: "ix_inbox_messages_completed",
                table: "inbox_messages",
                column: "completed_at",
                filter: "status IN ('Succeeded', 'Dead')");

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'freeside_queue_cleanup') THEN
                        RAISE EXCEPTION 'Role freeside_queue_cleanup is missing. Run src/Freeside.Infrastructure/Database/bootstrap-roles.sql as an admin first.';
                    END IF;
                END
                $$;


                GRANT SELECT, UPDATE, DELETE ON TABLE jobs, inbox_messages, outbox_messages TO freeside_queue_cleanup;

                -- Pending and Running rows are never touched: every statement requires a finished
                -- status. Rows that carry a dedupe key keep the key (with the body cleared) for
                -- 400 days, so a late replay of the same delivery or job is still a duplicate.
                CREATE FUNCTION queue_cleanup(batch integer) RETURNS bigint
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = public, pg_temp
                AS $fn$
                DECLARE
                    changed bigint := 0;
                    n bigint;
                BEGIN
                    IF batch IS NULL OR batch < 1 OR batch > 10000 THEN
                        RAISE EXCEPTION 'batch must be between 1 and 10000';
                    END IF;

                    -- jobs with a dedupe key: clear the body after 30 days (Succeeded) or 90 (Dead).
                    UPDATE jobs SET payload = '{}'::jsonb, last_error = NULL
                    WHERE id IN (
                        SELECT id FROM jobs
                        WHERE dedupe_key IS NOT NULL AND (payload <> '{}'::jsonb OR last_error IS NOT NULL)
                          AND ((status = 'Succeeded' AND completed_at < now() - interval '30 days')
                            OR (status = 'Dead' AND completed_at < now() - interval '90 days'))
                        ORDER BY id LIMIT batch FOR UPDATE SKIP LOCKED);
                    GET DIAGNOSTICS n = ROW_COUNT; changed := changed + n;

                    -- jobs: delete keyless rows at the same ages, keyed rows after 400 days.
                    DELETE FROM jobs
                    WHERE id IN (
                        SELECT id FROM jobs
                        WHERE (dedupe_key IS NULL
                               AND ((status = 'Succeeded' AND completed_at < now() - interval '30 days')
                                 OR (status = 'Dead' AND completed_at < now() - interval '90 days')))
                           OR (dedupe_key IS NOT NULL AND status IN ('Succeeded', 'Dead')
                               AND completed_at < now() - interval '400 days')
                        ORDER BY id LIMIT batch FOR UPDATE SKIP LOCKED);
                    GET DIAGNOSTICS n = ROW_COUNT; changed := changed + n;

                    -- outbox: delete after 7 days (Succeeded) or 90 (Dead).
                    DELETE FROM outbox_messages
                    WHERE id IN (
                        SELECT id FROM outbox_messages
                        WHERE (status = 'Succeeded' AND completed_at < now() - interval '7 days')
                           OR (status = 'Dead' AND completed_at < now() - interval '90 days')
                        ORDER BY id LIMIT batch FOR UPDATE SKIP LOCKED);
                    GET DIAGNOSTICS n = ROW_COUNT; changed := changed + n;

                    -- inbox: clear the raw webhook body after 35 days (Succeeded) or 90 (Dead),
                    -- keep (source, dedupe_key) for 400 days, then delete.
                    UPDATE inbox_messages SET payload = '', last_error = NULL
                    WHERE id IN (
                        SELECT id FROM inbox_messages
                        WHERE (payload <> '' OR last_error IS NOT NULL)
                          AND ((status = 'Succeeded' AND completed_at < now() - interval '35 days')
                            OR (status = 'Dead' AND completed_at < now() - interval '90 days'))
                        ORDER BY id LIMIT batch FOR UPDATE SKIP LOCKED);
                    GET DIAGNOSTICS n = ROW_COUNT; changed := changed + n;

                    DELETE FROM inbox_messages
                    WHERE id IN (
                        SELECT id FROM inbox_messages
                        WHERE status IN ('Succeeded', 'Dead') AND completed_at < now() - interval '400 days'
                        ORDER BY id LIMIT batch FOR UPDATE SKIP LOCKED);
                    GET DIAGNOSTICS n = ROW_COUNT; changed := changed + n;

                    RETURN changed;
                END
                $fn$;

                -- Set the grants while the migrator still owns the function: once it changes
                -- owner, a REVOKE from the migrator no longer reaches the owner's PUBLIC grant.
                REVOKE ALL ON FUNCTION queue_cleanup(integer) FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION queue_cleanup(integer) TO freeside_app;
                ALTER FUNCTION queue_cleanup(integer) OWNER TO freeside_queue_cleanup;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP FUNCTION IF EXISTS queue_cleanup(integer);
                REVOKE ALL ON TABLE jobs, inbox_messages, outbox_messages FROM freeside_queue_cleanup;
                """);

            migrationBuilder.DropIndex(
                name: "ix_outbox_messages_completed",
                table: "outbox_messages");

            migrationBuilder.DropIndex(
                name: "ix_jobs_completed",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "ix_inbox_messages_completed",
                table: "inbox_messages");
        }
    }
}
