using System.Data;
using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Results;

namespace MeowQuery.Core.Tests;

public sealed class MaskingTests
{
    private static MaskingEngine Engine(bool pii = true, string[]? exclude = null, params MaskingRule[] rules) =>
        MaskingEngine.For(new MaskingConfig { Enabled = true, PiiPreset = pii, HashSalt = "salt", Rules = rules, Exclude = exclude ?? [] })!;

    private static MaskingRule Rule(string match, MaskingStrategy strategy = MaskingStrategy.Full) => new(match, strategy, 0, 0);

    private static ColumnOrigin[] From(string column, string table = "Customers", string schema = "dbo", bool exact = true) => [new(schema, table, column, exact)];

    private static ColumnMask Mask(MaskingStrategy strategy, int first = 0, int last = 0, string salt = "salt") => new("c", strategy, first, last, salt);

    [Fact]
    public void Off_is_no_engine() => Assert.Null(MaskingEngine.For(new MaskingConfig { PiiPreset = true }));

    [Theory]
    [InlineData("email Email_Address WORK-EMAIL work_email workEmail", MaskingStrategy.Email)]
    [InlineData("phone PhoneNumber mobile home_phone homePhone card_number CreditCard PAN first_name LastName full_name middle_name customer_name ContactName", MaskingStrategy.Partial)]
    [InlineData("ssn national_id passport_number TaxId citizen_id id_card_number street_address AddressLine1 address_line2 home_address postal_code ZipCode ip_address ClientIp", MaskingStrategy.Full)]
    [InlineData("dob date_of_birth BirthDate birthday", MaskingStrategy.RedactType)]
    public void The_preset_knows(string columns, MaskingStrategy strategy)
    {
        foreach (var column in columns.Split(' '))
        {
            Assert.Equal(strategy, Engine().Find("dev", "x", From(column))?.Strategy);
            Assert.Equal(strategy, Engine().Find("dev", column, [])?.Strategy);
        }
    }

    [Theory]
    [InlineData("name")]
    [InlineData("total")]
    [InlineData("email_count")]
    [InlineData("company")]
    [InlineData("created_at")]
    [InlineData("")]
    // The ending is a whole field, not a substring: the docs promise *_phone, not these (spike D4).
    [InlineData("headphone")]
    [InlineData("smartphone")]
    [InlineData("microphone")]
    public void The_preset_leaves(string column) => Assert.Null(Engine().Find("dev", column, From(column)));

    [Fact]
    public void An_origin_counts_more_than_the_name_in_the_result()
    {
        Assert.NotNull(Engine().Find("dev", "x", From("email")));
        Assert.Null(Engine().Find("dev", "email", From("title")));
    }

    [Fact]
    public void The_most_specific_rule_wins_whatever_the_order()
    {
        var engine = Engine(true, null, Rule("*.*.*.email", MaskingStrategy.Null), Rule("dev.dbo.Customers.email", MaskingStrategy.Hash), Rule("dev.*.*.emai*"));
        Assert.Equal(MaskingStrategy.Hash, engine.Find("DEV", "e", From("EMAIL", "customers"))!.Strategy);
        Assert.Equal(MaskingStrategy.Full, engine.Find("dev", "e", From("email", "Other"))!.Strategy);
        Assert.Equal(MaskingStrategy.Null, engine.Find("prod", "e", From("email"))!.Strategy);
    }

    [Fact]
    public void Exclude_removes_what_the_preset_found_but_not_a_rule()
    {
        var engine = Engine(true, ["dev.dbo.Products.*", "*.*.*.contact_name"], Rule("dev.dbo.Products.full_name"));
        Assert.Null(engine.Find("dev", "e", From("email", "Products")));
        Assert.NotNull(engine.Find("dev", "e", From("email")));
        Assert.NotNull(engine.Find("dev", "e", From("full_name", "Products")));
        Assert.Null(engine.Find("dev", "contact_name", []));
        // No origin: this may be another table's.
        Assert.NotNull(engine.Find("dev", "email", []));
    }

    [Fact]
    public void Without_an_origin_a_rule_matches_by_the_columns_name()
    {
        var engine = Engine(false, null, Rule("dev.dbo.Customers.notes"), Rule("dev.hr.salaries.*"));
        Assert.NotNull(engine.Find("dev", "Notes", []));
        Assert.NotNull(engine.Find("dev", "n", From("notes", "#copy", exact: false)));
        Assert.Null(engine.Find("dev", "n", From("notes", "Orders")));
        Assert.Null(engine.Find("prod", "notes", []));
        // Or COUNT(*) would be masked everywhere.
        Assert.Null(engine.Find("dev", "count", []));
    }

    [Fact]
    public void A_view_is_matched_by_its_own_name_and_by_its_tables()
    {
        ColumnOrigin[] both = [new("dbo", "Customers", "secret"), new("dbo", "v", "shown")];
        Assert.NotNull(Engine(false, null, Rule("dev.dbo.v.shown")).Find("dev", "x", both));
        Assert.Equal("dbo.Customers.secret", Engine(false, null, Rule("dev.dbo.Customers.secret")).Find("dev", "x", both)!.Column);
    }

    [Theory]
    [InlineData(MaskingStrategy.Full, 0, 0, "123-45-6789", "***")]
    [InlineData(MaskingStrategy.Partial, 0, 4, "0912345678", "******5678")]
    [InlineData(MaskingStrategy.Partial, 1, 0, "Đặng", "Đ***")]
    [InlineData(MaskingStrategy.Partial, 0, 4, "5678", "***")]
    [InlineData(MaskingStrategy.Partial, 1, 1, "🐱ab🐶", "🐱**🐶")]
    [InlineData(MaskingStrategy.Partial, 1000, 1000, "abc", "***")]
    [InlineData(MaskingStrategy.Email, 0, 0, "john.doe@acme.com", "j***@acme.com")]
    [InlineData(MaskingStrategy.Email, 0, 0, "no address", "***")]
    [InlineData(MaskingStrategy.Email, 0, 0, "@acme.com", "***")]
    [InlineData(MaskingStrategy.Null, 0, 0, "x", null)]
    [InlineData(MaskingStrategy.RedactType, 0, 0, "x", "<masked:date>")]
    public void Strategies(MaskingStrategy strategy, int first, int last, string value, string? expected) =>
        Assert.Equal(expected, Mask(strategy, first, last).Apply(value, "date"));

    [Fact]
    public void Other_types_are_masked_as_the_text_they_would_show()
    {
        Assert.Equal("******5678", Mask(MaskingStrategy.Partial, last: 4).Apply(1912345678L, "bigint"));
        Assert.Equal("2***", Mask(MaskingStrategy.Partial, first: 1).Apply((short)2026, "int"));
        Assert.Equal("***", Mask(MaskingStrategy.Full).Apply(new DateOnly(1990, 1, 2), "date"));
        Assert.Equal("<masked:geography>", Mask(MaskingStrategy.RedactType).Apply("x", "master.sys.geography"));
        Assert.Equal("<masked:character varying>", Mask(MaskingStrategy.RedactType).Apply("x", "character varying(50)"));
        Assert.All(Enum.GetValues<MaskingStrategy>(), s => Assert.Null(Mask(s).Apply(DBNull.Value, "date")));
    }

    [Fact]
    public void A_hash_is_the_same_for_the_same_value_and_salt()
    {
        // Fixed, so that it stays the same after a restart and an upgrade.
        Assert.Equal("h:" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData("salt"u8, "42"u8)), Mask(MaskingStrategy.Hash).Apply(42, "int"));
        Assert.Equal(Mask(MaskingStrategy.Hash).Apply("42", "text"), Mask(MaskingStrategy.Hash).Apply(42L, "bigint"));
        Assert.NotEqual(Mask(MaskingStrategy.Hash).Apply(42, "int"), Mask(MaskingStrategy.Hash, salt: "other").Apply(42, "int"));
        // Whole, although the result would shorten them.
        var text = new string('x', 5_000);
        Assert.NotEqual(Mask(MaskingStrategy.Hash).Apply(text + "a", "text"), Mask(MaskingStrategy.Hash).Apply(text + "b", "text"));
    }

    [Fact]
    public async Task The_formatter_masks_and_says_which_columns()
    {
        var table = new DataTable();
        foreach (var name in new[] { "email", "a", "b", "n" }) table.Columns.Add(name, typeof(object));
        table.Rows.Add("me@x.com", "secret-a", "secret-b", 5);
        var formatter = new ResultFormatter("dev", 400, 80_000, Engine());
        await formatter.AddRowsAsync("SELECT", table.CreateDataReader(), default, null, [[], From("ssn"), null, []]);
        formatter.AddAffected("DELETE", 3);
        var response = formatter.Complete();
        Assert.Equal("""[["m***@x.com","***","***",5]]""", JsonDocument.Parse(response.Json).RootElement.GetProperty("data").GetProperty("statements")[0].GetProperty("rows").GetRawText());
        Assert.Equal(["b", "dbo.Customers.ssn", "email"], response.Stats!.MaskedColumns);
        Assert.Equal((1, 3, false), (response.Stats.RowsReturned, response.Stats.RowsAffected, response.Stats.Truncated));
    }
}
