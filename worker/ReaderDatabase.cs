using Npgsql;

internal static class ReaderDatabase
{
    // One target and one login. PostgreSQL checks the effective grants on every read.
    private const string Access = """
        SELECT current_user=session_user AND current_setting('transaction_read_only')='on'
            AND login.rolcanlogin AND NOT role.rolcanlogin
            AND NOT EXISTS (
                SELECT FROM pg_roles WHERE oid IN (login.oid,role.oid)
                AND (rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls))
            AND pg_has_role(login.oid,role.oid,'USAGE')
            AND NOT EXISTS (
                SELECT FROM pg_auth_members m WHERE m.member IN (login.oid,role.oid)
                AND (m.roleid<>role.oid OR m.admin_option))
            AND NOT has_database_privilege(current_database(),'CREATE')
            AND NOT EXISTS (
                SELECT FROM pg_namespace n WHERE has_schema_privilege(n.oid,'CREATE')
                OR (n.nspowner='catalog_migration'::regrole AND n.nspname<>'read_model'
                    AND has_schema_privilege(n.oid,'USAGE')))
            AND NOT EXISTS (
                SELECT FROM pg_class t JOIN pg_namespace n ON n.oid=t.relnamespace
                WHERE n.nspowner='catalog_migration'::regrole AND t.relkind IN ('r','p','v','m','f')
                AND (has_table_privilege(t.oid,'INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES,MAINTAIN')
                    OR has_any_column_privilege(t.oid,'INSERT,UPDATE,REFERENCES')))
            AND has_schema_privilege('read_model','USAGE')
            AND has_function_privilege('read_model.browse(jsonb,jsonb)','EXECUTE')
            AND has_function_privilege('read_model.detail(text[],jsonb)','EXECUTE')
            AND has_function_privilege('read_model.slice(text[],jsonb,boolean)','EXECUTE')
            AND has_function_privilege('read_model.photo_grants(bigint,bigint,jsonb)','EXECUTE')
            AND has_function_privilege('read_model.priced_product(text,jsonb,boolean,text)','EXECUTE')
        FROM pg_roles login JOIN pg_roles role ON role.rolname='catalog_reader'
        WHERE login.rolname=session_user
        """;

    public static NpgsqlDataSource? Configure(string connection)
    {
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connection);
            if (string.IsNullOrWhiteSpace(settings.Host) || settings.Host.Contains(',') ||
                string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(settings.Database) ||
                settings.Host is not ("127.0.0.1" or "::1") && settings.SslMode != SslMode.VerifyFull)
                return null;

            settings.SearchPath = "pg_catalog";
            settings.Options = (settings.Options + " -c default_transaction_read_only=on").TrimStart();
            return new NpgsqlDataSourceBuilder(settings.ConnectionString) { Name = "catalog.read" }.Build();
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or
            InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    public static async Task<bool> CanServe(NpgsqlDataSource data)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await using var check = data.CreateCommand(Access);
            return await check.ExecuteScalarAsync(limit.Token) is true;
        }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or
            InvalidOperationException or OperationCanceledException)
        {
            return false;
        }
    }
}
