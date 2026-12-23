# Development

[← README](../README.md)

You need the .NET 10 SDK, and Docker for the integration tests.

```
dotnet build -c Release
dotnet test --solution MeowQuery.slnx -c Release --max-parallel-test-modules 1
dotnet run --project src/MeowQuery.Cli -- --help
```

The test projects run one at a time, because one of them measures the start-up time.

## Installing your own build

```
dotnet pack src/MeowQuery.Cli -c Release -o out
dotnet tool update -g MeowQuery --version <version> --source out
```

If its version is the one installed, run `dotnet tool uninstall -g MeowQuery` first, because an update would keep the old one.

## Where things are

| Path | Contents |
|---|---|
| [`product.md`](../product.md) | Requirements and decisions |
| [`plan.md`](../plan.md) | Progress, measurements and what was tried |
| [`docs/spikes`](spikes) | Experiments behind the design |
| [`tests/corpus`](../tests/corpus/README.md) | SQL that must be refused or allowed |
| [`demo/demo.sql`](../demo/demo.sql) | The `--demo` database |
