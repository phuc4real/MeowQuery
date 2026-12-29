# Masking

[← README](../README.md)

Masking is off by default. This turns it on for the columns that the presets know, and for those you name:

```json
"Masking": {
  "Enabled": true,
  "Presets": ["pii", "pii-vi"],
  "HashSalt": "${MASKING_SALT}",
  "Rules": [
    { "Match": "dev.dbo.Customers.Notes", "Strategy": "full" },
    { "Match": "*.*.*.account_no", "Strategy": "hash" }
  ],
  "Exclude": [{ "Match": "dev.dbo.Products.full_name" }]
}
```

**What masking can't do:** know that a column holds personal data when no rule names it (free text above all), or stop conclusions from columns that aren't masked. For protection that holds, use the database's own: column permissions, views, SQL Server Dynamic Data Masking.

## Which columns

- **Rules:** `Match` is `source.schema.table.column`, where `*` stands for any text and case doesn't matter. The most specific rule wins, and a rule wins over the presets.
- **Preset `pii`:** goes by exact column names, ignoring `_`, `-`, spaces and case: `email`, `*_email`, `phone`, `*_phone`, `mobile`, `ssn`, `national_id`, `passport_number`, `tax_id`, `first_name`, `full_name`, `customer_name`, `date_of_birth`, `street_address`, `postal_code`, `ip_address`, `card_number` and a few more. An ending such as `*_email` or `*_phone` matches a whole final field — `work_email`, `workEmail`, `home_phone` — not any word that only ends in those letters, so `headphone` is left alone. It is short on purpose: `address` or `name` is not in it. Write rules for the rest.
- **Preset `pii-vi`:** Vietnamese names, with or without marks and in any style (`HoTen`, `so_dien_thoai`, `Ngày sinh`, `DiaChiGiaoHang`, `soCCCD`): people's names, phone, e-mail, birth date, address, identity papers, tax and insurance numbers, licence plates, bank accounts and cards. A bare `Ten` is not in it, since a product has one too, nor is `LoaiCCCD` or `DiaChiId`, which only say something about such a value.
- **`Exclude`:** only takes away what a preset found.

The agent is told:

- A result names its masked columns in `masked`, so `***` isn't taken for the data.
- The description of `execute_sql` says that personal data is masked.
- `search_objects` marks the masked columns at `full` detail.

## Strategies

| Strategy | Result |
|---|---|
| `full` | `***` |
| `partial` with `KeepFirst`, `KeepLast` | `******5678`, or `***` when nothing would be hidden |
| `email` | `j***@acme.com` |
| `hash` | `h:` and an HMAC-SHA256 with `HashSalt`: the same value always gives the same hash, so rows can be matched by it |
| `null` | `null` |
| `redact-type` | `<masked:date>` |

## Strict mode

The default. It reads each statement before anything runs, and refuses with `MASKING_VIOLATION` what could show a masked value, or what it can't follow. SQL that names nothing masked is left alone, except for the cases [below](#refused-whatever-the-sql-is-about).

| With a masked column | |
|---|---|
| Selected as it is, renamed or not, `SELECT *`, through joins, subqueries, CTEs, views, `UNION ALL` | runs, masked |
| `COUNT(email)`, `email IS NULL`, `INSERT … VALUES` | runs |
| `UPPER(email)`, `email + ''`, `CAST`, any other function | refused |
| `WHERE`, `JOIN … ON`, `ORDER BY`, `GROUP BY` | refused: the rows would tell the value |
| `DISTINCT`, `UNION`, `EXCEPT`, `INTERSECT` | refused: they compare values |
| Copies: `SELECT INTO`, `CREATE TABLE AS`, `INSERT … SELECT`, `SET notes = email` | refused |
| Functions and procedures that touch it, or whose text can't be read | refused |

### Refused whatever the SQL is about

When a database has masked columns, some things are refused there because they show data of any column: column statistics, the SQL of other sessions, SQL built at run time, and on SQL Server other databases and linked servers.

### Good to know

- A view's columns are masked when what is behind them is. If MeowQuery can't read a view's definition, all its columns are masked. On SQL Server `GRANT VIEW DEFINITION TO <user>` helps; the new right is picked up at the next schema change on that database, or on restart. If the view is harmless, `Exclude` its columns.
- The database's errors and messages lose the values they quote. A name can be lost with them.
- `search_objects` doesn't mark a view's column that is masked only for what is behind it. `execute_sql` masks it all the same.
- Each call takes longer than without masking, to ask the database whether its tables have changed: about 0.4 to 5 ms on a local database, most on SQL Server. Over a network it may be more.

## Best-effort mode

`"Mode": "best-effort"` only masks the columns of a result, and never refuses. Expressions, conditions, `UNION`, columns that a PostgreSQL view renames, copies and error messages can show the values. Use it with made-up data only.
