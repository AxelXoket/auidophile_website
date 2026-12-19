using Npgsql;

namespace Catalog.Accounts;

internal static class AccountDatabase
{
    internal static NpgsqlConnectionStringBuilder? Configure(string connection)
    {
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connection);
            if (string.IsNullOrWhiteSpace(settings.Host) || settings.Host.Contains(',') ||
                string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(settings.Database) ||
                settings.Host is not ("127.0.0.1" or "::1") && settings.SslMode != SslMode.VerifyFull)
                return null;
            settings.SearchPath = "pg_catalog";
            return settings;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or
            InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    internal static async Task<bool> StartAsync(WebApplication app, CancellationToken cancellation = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var data = app.Services.GetRequiredService<NpgsqlDataSource>();
            await using var check = data.CreateCommand(Access);
            if (await check.ExecuteScalarAsync(limit.Token) is not true) return false;
        }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or
            InvalidOperationException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return false;
        }
        await app.StartAsync(cancellation);
        return true;
    }

    // Compare effective permissions without running functions that consume a login number or write data.
    private const string Access = """
        WITH allowed(schema_name) AS (
            VALUES ('accounts'), ('read_model'), ('membership'), ('research'), ('alerts')
        ), app_schemas AS (
            SELECT oid, nspname FROM pg_namespace
            WHERE nspowner='catalog_migration'::regrole OR nspname='catalog_text'
        ), isolation AS (
            SELECT policyname, roles, cmd, permissive, qual, with_check
            FROM pg_policies WHERE schemaname='accounts' AND tablename='collection'
        ), required(id) AS (
            SELECT unnest(ARRAY[
                'accounts.hit(bytea)', 'accounts.reserve_registration(bytea,bytea,bytea,text,bytea)',
                'accounts.verify_registration(bytea,bytea)', 'accounts.lookup(bytea)',
                'accounts.enroll(bytea,bytea,bigint,bytea[])', 'accounts.factor_secret(bytea)',
                'accounts.enter_session(bytea,boolean)', 'accounts.sign_out(bytea)', 'accounts.erase_member(bytea)',
                'accounts.export_page(bytea,text,text)', 'accounts.remove_request(bytea,uuid)',
                'accounts.chat_history(bytea,boolean)', 'accounts.login_position()',
                'accounts.start_session(bytea,uuid,bytea,boolean,boolean,bigint)',
                'accounts.finish_session(bytea,bigint,bytea,bytea,boolean)',
                'accounts.active_sessions(bytea,integer)', 'accounts.end_sessions(bytea)',
                'membership.status_for(bytea)', 'alerts.save(bytea,text,text,jsonb,text,text,numeric)',
                'alerts.list_items(bytea,boolean)', 'alerts.modify(bytea,uuid,boolean)',
                'research.enabled(bytea)', 'research.library(bytea,uuid)',
                'research.refresh(bytea,uuid,bytea,bytea,bigint)', 'research.cancel(bytea,uuid)',
                'research.submit(bytea,text,bytea,bytea,jsonb)', 'research.read_job(bytea,uuid,bigint)'
            ]::regprocedure[])
        )
        SELECT session_user=current_user AND login.rolcanlogin AND NOT role.rolcanlogin
            AND current_setting('transaction_read_only')='off' AND current_setting('row_security')='on'
            AND NOT EXISTS (
                SELECT FROM pg_roles WHERE oid IN (login.oid,role.oid)
                AND (rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls))
            AND pg_has_role(login.oid,role.oid,'USAGE')
            AND NOT EXISTS (
                SELECT FROM pg_auth_members m WHERE m.member IN (login.oid,role.oid)
                AND (m.roleid<>role.oid OR m.admin_option))
            AND NOT has_database_privilege(current_database(),'CREATE')
            AND NOT EXISTS (SELECT FROM pg_namespace WHERE has_schema_privilege(oid,'CREATE'))
            AND NOT EXISTS (
                SELECT FROM allowed a LEFT JOIN app_schemas n ON n.nspname=a.schema_name
                WHERE n.oid IS NULL OR NOT has_schema_privilege(n.oid,'USAGE')
                    OR has_schema_privilege(n.oid,'USAGE WITH GRANT OPTION'))
            AND NOT EXISTS (SELECT FROM app_schemas WHERE nspname NOT IN (SELECT schema_name FROM allowed)
                AND has_schema_privilege(oid,'USAGE'))
            -- Match the PostgreSQL 18 rendering of both predicates from migration 001.
            AND (SELECT count(*) FROM isolation)=1
            AND EXISTS (SELECT FROM isolation WHERE policyname='account_isolation'
                AND roles=ARRAY['public']::name[] AND cmd='ALL' AND permissive='PERMISSIVE'
                AND qual=with_check
                AND qual=$policy$(account_id = (NULLIF(current_setting('app.account_id'::text, true), ''::text))::uuid)$policy$)
            AND row_security_active('accounts.collection')
            AND (SELECT relforcerowsecurity FROM pg_class WHERE oid='accounts.collection'::regclass)
            AND has_table_privilege('accounts.collection','SELECT')
            AND has_table_privilege('accounts.collection','INSERT')
            AND has_table_privilege('accounts.collection','DELETE')
            AND has_table_privilege('read_model.variant_ids','SELECT')
            AND NOT EXISTS (
                SELECT FROM pg_class t JOIN app_schemas n ON n.oid=t.relnamespace
                WHERE t.relkind IN ('r','p','v','m','f') AND (
                    has_table_privilege(t.oid,'UPDATE,TRUNCATE,TRIGGER,REFERENCES,MAINTAIN')
                    OR has_table_privilege(t.oid,'DELETE WITH GRANT OPTION')
                    OR has_any_column_privilege(t.oid,'UPDATE,REFERENCES,SELECT WITH GRANT OPTION,INSERT WITH GRANT OPTION')
                    OR t.oid<>'accounts.collection'::regclass AND (
                        has_table_privilege(t.oid,'DELETE') OR has_any_column_privilege(t.oid,'INSERT')
                        OR t.oid<>'read_model.variant_ids'::regclass AND has_any_column_privilege(t.oid,'SELECT'))))
            AND NOT EXISTS (
                SELECT FROM pg_class t JOIN app_schemas n ON n.oid=t.relnamespace
                WHERE CASE WHEN t.relkind='S' THEN has_sequence_privilege(t.oid,'USAGE,SELECT,UPDATE')
                    ELSE false END)
            AND NOT EXISTS (SELECT FROM required WHERE NOT has_function_privilege(id,'EXECUTE')
                OR has_function_privilege(id,'EXECUTE WITH GRANT OPTION'))
            AND NOT EXISTS (
                SELECT FROM pg_proc p JOIN app_schemas n ON n.oid=p.pronamespace
                WHERE n.nspname<>'catalog_text' AND p.oid NOT IN (SELECT id FROM required)
                AND has_function_privilege(p.oid,'EXECUTE'))
        FROM pg_roles login JOIN pg_roles role ON role.rolname='catalog_account'
        WHERE login.rolname=session_user
        """;
}
