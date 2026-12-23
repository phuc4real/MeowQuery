using MeowQuery.Core.Configuration;

namespace MeowQuery.Core.Tests;

public sealed class ConfigTests : IDisposable
{
    private const string Secret = "S3cret-Value";
    private readonly string _dir = Directory.CreateTempSubdirectory("meowquery-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ConfigResult Load(string json, bool isWindows = true, params (string Key, string Value)[] env)
    {
        File.WriteAllText(Path.Combine(_dir, "meowquery.json"), json);
        return ConfigLoader.Load(new ConfigInput(env.ToDictionary(e => e.Key, e => e.Value), "meowquery.json", IsWindows: isWindows, WorkingDirectory: _dir));
    }

    private ConfigResult LoadSource(string fields, params (string Key, string Value)[] env) => Load($$"""{"Sources":[{"Id":"a",{{fields}}}]}""", true, env);

    private static ConfigResult LoadDsn(string dsn, params (string Key, string Value)[] env) =>
        ConfigLoader.Load(new ConfigInput(env.ToDictionary(e => e.Key, e => e.Value), Dsn: dsn));

    private static SourceConfig Only(ConfigResult result)
    {
        Assert.Empty(result.Errors);
        return Assert.Single(result.Config!.Sources);
    }

    private static void HasError(ConfigResult result, string part)
    {
        Assert.Null(result.Config);
        Assert.Contains(result.Errors, e => e.Contains(part, StringComparison.Ordinal));
    }

    [Fact]
    public void The_example_of_the_PRD_loads()
    {
        var prd = File.ReadAllText(Path.Combine(RepoRoot(), "product.md")).ReplaceLineEndings("\n");
        var from = prd.IndexOf("```json\n", prd.IndexOf("**FR-5.5", StringComparison.Ordinal), StringComparison.Ordinal) + 8;
        var json = prd[from..prd.IndexOf("```", from, StringComparison.Ordinal)];
        (string, string)[] env = [("CORP_USER", "jdoe"), ("CORP_PASSWORD", Secret), ("PG_USER", "app"), ("PG_PASSWORD", Secret)];

        var config = Load(json, true, env).Config!;
        Assert.Equal(["dev_sql", "shared_sql", "dev_pg", "local"], config.Sources.Select(s => s.Id));
        Assert.Equal(SqlServerAuth.Integrated, config.Sources[0].Authentication);
        Assert.Equal("CORP", config.Sources[1].Domain);
        Assert.Equal(PostgresSslMode.Disable, config.Sources[2].SslMode);
        Assert.Equal(Path.Combine(_dir, "data", "dev.db"), config.Sources[3].FilePath);
        Assert.Equal(Path.Combine(_dir, "logs"), config.Audit.Directory);
        Assert.Equal("dev-salt", config.Masking.HashSalt);
        Assert.Equal(2, config.Masking.Rules.Count);

        HasError(Load(json, true, env[..3]), "environment variable 'PG_PASSWORD' is not set");
        var linux = Load(json, false, env);
        Assert.Contains("supported on Windows only", Assert.Single(linux.Errors));
    }

    internal static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "MeowQuery.slnx"))) dir = Path.GetDirectoryName(dir)!;
        return dir;
    }

    [Fact]
    public void Defaults_apply()
    {
        var config = LoadDsn("postgres://u@h").Config!;
        Assert.Equal(new DefaultsConfig(400, 40, 15), config.Defaults);
        Assert.Equal(80_000, config.MaxResponseChars);
        Assert.Equal(ToolNameSuffix.Auto, config.ToolNameSuffix);
        Assert.False(config.Masking.Enabled);
        Assert.True(config.Audit.Enabled);
        Assert.True(Path.IsPathRooted(config.Audit.Directory));
        Assert.Equal("default", config.Sources[0].Id);
        Assert.Equal(10, config.Sources[0].MaxPoolSize);
    }

    [Fact]
    public void Flags_win_over_environment_over_file()
    {
        const string json = """{"Defaults":{"MaxRows":1,"QueryTimeout":2,"ConnectionTimeout":3},"Sources":[{"Id":"a","Dsn":"postgres://u@h"}]}""";
        File.WriteAllText(Path.Combine(_dir, "c.json"), json);
        var env = new Dictionary<string, string> { ["MEOWQUERY__Defaults__QueryTimeout"] = "20", ["MEOWQUERY__Defaults__MaxRows"] = "10" };
        var config = ConfigLoader.Load(new ConfigInput(env, Path.Combine(_dir, "c.json"), MaxRows: 100)).Config!;
        Assert.Equal(new DefaultsConfig(100, 20, 3), config.Defaults);
    }

    [Theory]
    [InlineData("${V}", "x", "x")]
    [InlineData("a${V}b", "x", "axb")]
    [InlineData("${V:-d}", "", "d")]
    [InlineData("${V:-d}", "x", "x")]
    [InlineData("${NOPE:-}z", "x", "z")]
    [InlineData("${V}", "${V}", "${V}")]
    public void Variables_are_replaced_once(string template, string value, string expected) =>
        Assert.Equal(expected, Only(LoadSource($"\"Dsn\":\"postgres://u@h\",\"Description\":\"{template}\"", ("V", value))).Description);

    [Fact]
    public void A_malformed_variable_is_an_error() =>
        HasError(LoadSource("\"Dsn\":\"postgres://u@h\",\"Description\":\"${V\""), "malformed");

    [Theory]
    [InlineData("p@ss/w#rd?%41:x")]
    [InlineData("plain")]
    public void A_password_variable_in_a_dsn_is_taken_as_it_is(string password)
    {
        var source = Only(LoadDsn("postgres://${U:-a/b@c}:${P}@${H}/app", ("P", password), ("H", "host:6000")));
        Assert.Equal((password, "a/b@c", "host", 6000), (source.Password!, source.User!, source.Host!, source.Port!.Value));
    }

    [Fact]
    public void A_dsn_that_is_one_variable_is_an_ordinary_dsn() =>
        Assert.Equal("p@s", Only(LoadDsn("${D}", ("D", "postgres://u:p%40s@h"))).Password);

    [Fact]
    public void A_sql_server_dsn_is_read_in_full()
    {
        var s = Only(LoadDsn("sqlserver://us%40er:p%3Aw@db.local:1444/Sales?encrypt=true&trustServerCertificate=false&instanceName=SQLEXPRESS&applicationIntent=ReadOnly"));
        Assert.Equal((DbEngine.SqlServer, "us@er", "p:w", "db.local", 1444, "Sales"), (s.Engine, s.User, s.Password, s.Host, s.Port!.Value, s.Database));
        Assert.Equal((true, false, "SQLEXPRESS", true, SqlServerAuth.Sql), (s.Encrypt!.Value, s.TrustServerCertificate!.Value, s.InstanceName, s.ReadOnlyIntent, s.Authentication));
    }

    [Theory]
    [InlineData("postgres", "disable", PostgresSslMode.Disable)]
    [InlineData("postgresql", "require", PostgresSslMode.Require)]
    [InlineData("postgres", "verify-ca", PostgresSslMode.VerifyCa)]
    [InlineData("postgres", "verify-full", PostgresSslMode.VerifyFull)]
    public void A_postgres_dsn_is_read_in_full(string scheme, string mode, PostgresSslMode expected)
    {
        var s = Only(LoadDsn($"{scheme}://u:p@[::1]:5433/app?sslmode={mode}&sslrootcert=/ca.pem&search_path=app"));
        Assert.Equal((DbEngine.PostgreSql, "::1", 5433, expected, "app"), (s.Engine, s.Host, s.Port!.Value, s.SslMode!.Value, s.SearchPath));
        Assert.True(Path.IsPathRooted(s.SslRootCert));
    }

    [Theory]
    [InlineData("mysql://u:" + Secret + "@h")]
    [InlineData(Secret)]
    [InlineData("postgres://u:" + Secret + "/x@h/db")]
    [InlineData("postgres://u:" + Secret + "?x@h/db")]
    [InlineData("postgres://u:" + Secret + "#x@h/db")]
    [InlineData("postgres://u:x@" + Secret + "@h/db")]
    [InlineData("postgres://u:" + Secret + "/db")]
    [InlineData("postgres://u:x@h/db?" + Secret + "=1")]
    [InlineData("postgres://u:x@h/db?sslmode=" + Secret)]
    [InlineData("sqlserver://u:x@h:" + Secret)]
    [InlineData("postgres://u%3A" + Secret + "@h/db")]
    [InlineData("postgres://u:" + Secret + "@:5432/db")]
    [InlineData("sqlserver://u:x@h?encrypt=" + Secret)]
    public void A_bad_dsn_fails_and_is_never_repeated(string dsn)
    {
        var result = LoadDsn(dsn);
        Assert.NotEmpty(result.Errors);
        Assert.DoesNotContain(result.Errors, e => e.Contains(Secret, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("dev_pg-2", true)]
    [InlineData("abcdefghijklmnopqrstuvwx", true)]
    [InlineData("abcdefghijklmnopqrstuvwxy", false)]
    [InlineData("Dev", false)]
    [InlineData("dev.pg", false)]
    [InlineData("a__b", false)]
    [InlineData("_x", false)]
    [InlineData("x-", false)]
    [InlineData("a\\n", false)]
    public void Source_ids_follow_the_rule(string id, bool ok)
    {
        var result = Load($$"""{"Sources":[{"Id":"{{id}}","Dsn":"postgres://u@h"}]}""");
        if (ok) Assert.Empty(result.Errors);
        else HasError(result, "Sources[0].Id");
    }

    [Theory]
    [InlineData("""{}""", "Sources: at least one")]
    [InlineData("""{"Sources":{"Id":"a"}}""", "Sources: must be a list")]
    [InlineData("""{"Sources":["x"]}""", "Sources[0]: must be an object")]
    [InlineData("""{"Sources":[{"Dsn":"postgres://u@h"}]}""", "Sources[0].Id: is required")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"},{"Id":"a","Dsn":"postgres://u@h"}]}""", "Sources[1].Id: 'a' is used")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"},{"Id":"b","Dsn":"postgres://u@h"}],"ToolNameSuffix":"never"}""", "'never' needs exactly one")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Tools":[{"Name":"execute_sql","Source":"b"}]}""", "there is no source 'b'")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Tools":[{"Name":"run","Source":"a"}]}""", "Tools[0].Name: 'run' is not one of")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Tools":[{"Name":"execute_sql","Source":"a"},{"Name":"execute_sql","Source":"a"}]}""", "listed twice")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Tools":[{"Name":"execute_sql","Source":"a","ReadOnyl":true}]}""", "Tools[0].ReadOnyl: unknown setting")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Defaults":{"MaxRows":-1}}""", "Defaults.MaxRows")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Defaults":{"QueryTimeout":"soon"}}""", "Defaults.QueryTimeout: 'soon'")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Masking":{"Rules":[{"Match":"a.b.c","Strategy":"full"}]}}""", "Masking.Rules[0].Match")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Masking":{"Rules":[{"Match":"a.b.c.d","Strategy":"hash"}]}}""", "needs Masking.HashSalt")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Masking":{"Rules":[{"Match":"typo.b.c.d","Strategy":"full"}]}}""", "a source that does not exist")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Masking":{"Presets":["gdpr"]}}""", "not a known preset")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Masking":{"Mode":"loose"}}""", "Masking.Mode: 'loose'")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Audit":{"SqlText":"redact-literals"}}""", "Audit.SqlText")]
    [InlineData("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}""", "cannot read the config file")]
    public void Config_errors_name_the_setting(string json, string expected) => HasError(Load(json), expected);

    [Theory]
    [InlineData("", true)]
    [InlineData(",\"Mode\":\"strict\"", true)]
    [InlineData(",\"Mode\":\"best-effort\"", false)]
    public void Masking_is_strict_unless_told_otherwise(string mode, bool strict)
    {
        var result = Load($$$"""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Masking":{"Enabled":true,"Presets":["pii"]{{{mode}}}}}""");
        Assert.Empty(result.Errors);
        Assert.Equal(strict, result.Config!.Masking.Strict);
    }

    [Theory]
    [InlineData("\"Host\":\"h\"", "Type: is required")]
    [InlineData("\"Type\":\"sqlserver\",\"User\":\"u\",\"Password\":\"p\"", "Host: is required")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"User\":\"u\"", "Password: is required")]
    [InlineData("\"Type\":\"postgres\",\"Host\":\"h\"", "User: is required")]
    [InlineData("\"Type\":\"postgres\",\"Host\":\"h\",\"User\":\"u\",\"Encrypt\":true", "Encrypt: is not a setting of postgres")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"ntlm\",\"User\":\"u\",\"Password\":\"p\"", "Domain: is required")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"ntlm\",\"Domain\":\"D\",\"User\":\"E\\\\u\",\"Password\":\"p\"", "'D' and the domain in User disagree")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"integrated\",\"User\":\"u\"", "current Windows user")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"entra-service-principal\",\"User\":\"id\"", "Password: is required")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"entra-service-principal\",\"Password\":\"p\"", "User: is required")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"entra-default\",\"User\":\"id\",\"Password\":\"p\"", "Password: ")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"entra-managed-identity\",\"Domain\":\"D\"", "Domain: ")]
    [InlineData("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"entra-default\",\"Encrypt\":false", "Encrypt: must be on")]
    [InlineData("\"ConnectionString\":\"Host=h\"", "Type: is required")]
    [InlineData("\"Type\":\"postgres\",\"ConnectionString\":\"Host=h\",\"Host\":\"h\"", "cannot be combined")]
    [InlineData("\"Type\":\"sqlserver\",\"Dsn\":\"postgres://u@h\"", "disagree")]
    [InlineData("\"Host\":\"other\",\"Dsn\":\"postgres://u@h\"", "'other' and the Dsn's 'h' disagree")]
    [InlineData("\"Password\":\"" + Secret + "\",\"Dsn\":\"postgres://u:x" + Secret + "@h\"", "*** and the Dsn's *** disagree")]
    [InlineData("\"Type\":\"postgres\",\"ConnectionString\":\"Host=h;" + Secret + "\"", "not a valid connection string")]
    [InlineData("\"Type\":\"postgres\",\"Host\":\"h\",\"User\":\"u\",\"Port\":\"${P}\"", "Port: '${P}'")]
    public void Source_errors_name_the_setting_and_no_secret(string fields, string expected)
    {
        var result = LoadSource(fields, ("P", Secret));
        HasError(result, expected);
        Assert.DoesNotContain(result.Errors, e => e.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public void One_variable_for_user_and_password_is_refused()
    {
        var result = LoadDsn("postgres://${CREDS}@h/db", ("CREDS", "u:" + Secret));
        HasError(result, "':' inside the user name");
        Assert.DoesNotContain(Secret, string.Concat(result.Errors));
    }

    [Theory]
    [InlineData("\"Domain\":\"D\",\"Dsn\":\"sqlserver://u:p@h?authentication=ntlm&domain=${P}\"")]
    [InlineData("\"Dsn\":\"sqlserver://D%5Cu:p@h?authentication=ntlm&domain=${P}\"")]
    [InlineData("\"Host\":\"x\",\"Dsn\":\"postgres://u@${P}\"")]
    [InlineData("\"Port\":1,\"Dsn\":\"postgres://u:" + Secret + "/db\"")]
    public void A_conflict_never_shows_a_variables_value(string fields)
    {
        var result = LoadSource(fields, ("P", Secret));
        HasError(result, "disagree");
        Assert.DoesNotContain(Secret, string.Concat(result.Errors));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("\"${EMPTY}\"")]
    public void An_empty_ReadOnly_is_an_error(string value) => HasError(
        Load($$"""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Tools":[{"Name":"execute_sql","Source":"a","ReadOnly":{{value}}}]}""", true, ("EMPTY", "")),
        "Tools[0].ReadOnly: is empty");

    [Fact]
    public void An_empty_variable_does_not_undo_ReadOnly() => HasError(
        Load("""{"Sources":[{"Id":"a","Dsn":"postgres://u@h"}],"Tools":[{"Name":"execute_sql","Source":"a","ReadOnly":true}]}""", true, ("MEOWQUERY__Tools__0__ReadOnly", "")),
        "Tools[0].ReadOnly: is empty");

    [Fact]
    public void An_empty_connection_setting_is_an_error() =>
        HasError(LoadSource("\"Dsn\":\"postgres://u@h\",\"SslMode\":\"${E}\"", ("E", "")), "SslMode: is empty");

    [Fact]
    public void Every_error_is_reported_together() =>
        Assert.Equal(3, Load("""{"Sources":[{"Id":"A","Dsn":"postgres://u@h"}],"Defaults":{"MaxRows":-1},"Nope":1}""").Errors.Count);

    [Fact]
    public void Fields_that_agree_with_the_dsn_are_fine() =>
        Assert.Equal(5432, Only(LoadSource("\"Host\":\"H\",\"Port\":5432,\"Dsn\":\"postgres://u@h:5432\"")).Port);

    [Fact]
    public void Ntlm_takes_the_domain_from_the_user_and_warns_without_encryption()
    {
        var result = LoadSource("\"Type\":\"sqlserver\",\"Host\":\"h\",\"Authentication\":\"ntlm\",\"User\":\"CORP\\\\jdoe\",\"Password\":\"p\",\"Encrypt\":false");
        Assert.Equal(("CORP", "jdoe"), (Only(result).Domain, Only(result).User));
        Assert.Contains("without encryption", Assert.Single(result.Warnings));
    }

    [Theory]
    [InlineData("\"Dsn\":\"postgres://u:" + Secret + "@h:1/db\"", "postgres://u:***@h:1/db")]
    [InlineData("\"Type\":\"sqlserver\",\"ConnectionString\":\"Server=h;PWD=" + Secret + "\"", "server=h;pwd=***")]
    [InlineData("\"Type\":\"sqlserver\",\"ConnectionString\":\"Server=h;Password='" + Secret + ";x'\"", "server=h;password=***")]
    [InlineData("\"Type\":\"postgres\",\"ConnectionString\":\"Host=h;PSW=" + Secret + ";SSL Password=" + Secret + "\"", "host=h;psw=***;ssl password=***")]
    [InlineData("\"Dsn\":\"postgres://a%40b@h\"", "postgres://a%40b@h")]
    public void A_source_shown_has_no_password(string fields, string expected)
    {
        var source = Only(LoadSource(fields));
        Assert.Equal(expected, source.ToString());
    }

    [Theory]
    [InlineData("\"Dsn\":\"postgres://u:p%40ss@h\"", "p@ss")]
    [InlineData("\"Type\":\"sqlserver\",\"ConnectionString\":\"Server=h;Password='p;ss'\"", "p;ss")]
    [InlineData("\"Type\":\"postgres\",\"ConnectionString\":\"Host=h;PSW=p-ss\"", "p-ss")]
    public void The_password_is_taken_out_of_a_drivers_message(string fields, string password)
    {
        var redactor = new Redactor([Only(LoadSource(fields))]);
        Assert.Equal("failed: *** and ***", redactor.Redact($"failed: {password} and {Uri.EscapeDataString(password)}"));
    }
}
