# chdb

A .NET Core binding for [chdb](https://doc.chdb.io) library.

![GitHub License](https://img.shields.io/github/license/chdb-io/chdb-dotnet)
![example workflow](https://github.com/chdb-io/chdb-dotnet/actions/workflows/dotnet.yml/badge.svg)
![NuGet Version](https://img.shields.io/nuget/vpre/chdb)
![NuGet Downloads](https://img.shields.io/nuget/dt/chdb)

### Architecture

<div align="center">
  <img src="https://github.com/chdb-io/chdb-dotnet/raw/main/chdb-dotnet.png" width="450">
</div>

### Usage

Running on platforms: linux and osx, on x64 and arm64, and windows, on x64 only.

>Note for windows users - chdb needs .NET 8 or later, Windows 10 1607 / Windows Server 2016 or later, and a CPU
>with AVX2. In SQL, write paths with forward slashes, e.g. `file('C:/data/x.csv')`: a backslash starts an escape
>sequence. .NET threads have a stack of 1.5 MB there: run a query that fails with `Stack size too large`, because
>it is deeply nested, on a `Thread` with a larger `maxStackSize`.

```bash
# install the package to your project
dotnet add package chdb
```

The native library comes in a package per platform (`chdb-linux-x64`, `chdb-linux-arm64`, `chdb-osx-x64`,
`chdb-osx-arm64`, `chdb-win-x64`), which NuGet picks from the `chdb` package's `runtime.json` only when the project
names a runtime identifier: set `<RuntimeIdentifier>linux-x64</RuntimeIdentifier>` (or `win-x64`, ...) in the project,
or pass `-r <rid>` to `dotnet build`/`run`/`publish`.

Then you can use it in your code like this:

```csharp
using ChDb;

var version = ChDb.ChDb.Query("select version()");
Console.WriteLine(version?.Text);
// 26.12.1.1
var s = new Session();
var formats = s.Query("select * from system.formats where is_output = 1", "PrettyCompact");
Console.WriteLine(formats?.Text);
// ┌─name───────────────────────────────────────┬─is_input─┬─is_output─┬─supports_parallel_parsing─┬─supports_parallel_formatting─┐
// │ Prometheus                                 │        0 │         1 │                         0 │                            0 │
// │ PostgreSQLWire                             │        0 │         1 │                         0 │                            0 │
// │ MySQLWire                                  │        0 │         1 │                         0 │                            0 │
// │ JSONEachRowWithProgress                    │        0 │         1 │                         0 │                            0 │
// │ ODBCDriver2                                │        0 │         1 │                         0 │                            0 │
// ...
var columns = s.Query("DESCRIBE s3('https://datasets-documentation.s3.eu-west-3.amazonaws.com/house_parquet/house_0.parquet')");
Console.WriteLine(columns?.Text);
```

or use it right in F# interactive with `dotnet fsi`:

```fsharp
#r "nuget: chdb"

open ChDb

// print out result in the TabSeparated format by default
let result = ChDb.Query "select version()"
printfn "%s" result.Text
// or save result to a text or binary file in any supported format
let result = ChDb.Query("select * from system.formats where is_output = 1", "CSVWithNames")
System.IO.File.WriteAllBytes("supported_formats.csv", result.Buf)
```

### Scalar functions

SQL can call functions written in .NET. `ChDb.RegisterScalarFunction` registers a `Func` of up to four
parameters, computed per row, or an `Action` that computes a whole batch of rows at once, in the manner of
DuckDB.NET's `RegisterScalarFunction`. It needs chdb-core v26.11.2-rc.3 or later, which this package pins:
with an older libchdb everything else works, and registering or dropping a function throws a
`NotSupportedException`.

```csharp
using ChDb;

// computed per row: the CLR types give the ClickHouse types, Int64 to Int64 here
ChDb.ChDb.RegisterScalarFunction<long, long>("plus_one", x => x + 1);
Console.WriteLine(ChDb.ChDb.Query("SELECT plus_one(toInt64(number)) FROM numbers(3)")?.Text);
// 1
// 2
// 3

// declared with ClickHouse types of its own, and taking NULLs as null
ChDb.ChDb.RegisterScalarFunction<DateTime?, string>("day_name", d => d?.DayOfWeek.ToString() ?? "no date",
    new ScalarFunctionOptions { ArgumentTypes = ["Date"] });
Console.WriteLine(ChDb.ChDb.Query("SELECT day_name(toDate('2024-02-29')), day_name(NULL)")?.Text);
// Thursday	no date

// computed per batch of rows, with a reader per argument and a writer for the results
ChDb.ChDb.RegisterScalarFunction<double, double, double>("weighted", (readers, writer, rows) =>
{
    for (var row = 0; row < rows; row++)
        writer.WriteValue(readers[0].GetValue<double>(row) * readers[1].GetValue<double>(row), row);
});
Console.WriteLine(ChDb.ChDb.Query("SELECT weighted(price, quantity) FROM values('price Float64, quantity Float64', (3.5, 2), (4, 3))")?.Text);
// 7
// 12

// an exception fails the query with its message
ChDb.ChDb.RegisterScalarFunction<string, int>("parse_int", int.Parse);
Console.WriteLine(ChDb.ChDb.Query("SELECT parse_int('x')")?.ErrorMessage);
// Code: 754. DB::Exception: Scalar function 'parse_int' failed on a batch of 1 rows:
// System.FormatException: The input string 'x' was not in a correct format: ... (UDF_EXECUTION_FAILED)

// a function stays registered until it is dropped
ChDb.ChDb.DropScalarFunction("plus_one");
```

By default the CLR types of the parameters and the result give the ClickHouse types. `ScalarFunctionOptions`
can declare others with `ArgumentTypes` and `ReturnType`, e.g. `"DateTime64(3, 'UTC')"` or `"Nullable(String)"`.
An argument of another type is accepted when it converts to the declared one without loss, e.g. an `Int32` for an
`Int64`, but not a `UInt64` such as `numbers()` gives: cast it with `toInt64`. chDB converts a result to the
declared type and fails the query on a value that does not fit, a NULL included unless the type is `Nullable`.

| CLR type | Default ClickHouse type | A parameter takes | A result is passed as |
| --- | --- | --- | --- |
| `bool` | `Bool` | `Bool` | Arrow boolean |
| `sbyte`, `short`, `int`, `long` | `Int8`, `Int16`, `Int32`, `Int64` | any integer that fits | Arrow integer of the width |
| `byte`, `ushort`, `uint`, `ulong` | `UInt8`, `UInt16`, `UInt32`, `UInt64` | any integer that fits | Arrow integer of the width |
| `float`, `double` | `Float32`, `Float64` | floating-point numbers (`BFloat16` too) and integers | Arrow float, double |
| `decimal` | `Decimal(38, 18)` | `Decimal` that fits `System.Decimal`, integers | text, which chDB parses |
| `string` | `String` | `String`, `FixedString`; `Enum`, `Int128`, `UInt256`, ... as text | Arrow UTF-8 |
| `byte[]` | `String`, binary strings | `String`, `FixedString` | Arrow binary |
| `DateTime` | `DateTime64(6)` | `Date`, `Date32`, `DateTime`, `DateTime64`, as UTC | microseconds since 1970 UTC |
| `Guid` | `UUID` | `UUID` | text, which chDB parses |
| `T?` of a value type | as `T`; `Nullable(...)` for a result | NULL as `null` | NULL for `null` |
| `object` | none: declare the type | the value as its CLR type above | |

A `DateTime` argument is a UTC instant whatever the time zone of its column, and a date is its midnight in UTC.
A `DateTime` result of kind `Local` is converted to UTC, one of kind `Unspecified` is taken as UTC. Arguments of
other types, such as `Array`, `Tuple` or `Map`, fail the query with a message naming the type. A batch function
gets an `IScalarFunctionReader` per argument (`IsValid`, `GetValue<T>`, `GetValue`) and an `IScalarFunctionWriter`
(`WriteValue`, `WriteNull`), which are valid during its call only; a row it does not write is NULL.

The options also set how chDB calls the function:

- `HandlesNulls`: the function handles NULL arguments itself: they reach it as `null`, and the result keeps its
  declared type. Otherwise a row with a NULL argument yields NULL without calling the function, and the result
  becomes `Nullable` when an argument can be NULL. On by default for a function with a nullable value type
  parameter, such as `int?`; a NULL for a parameter that cannot take it, such as `int`, fails the query.
- `IsPureFunction`: the function returns the same result for the same arguments, so chDB may evaluate a call with
  constant arguments once. Set it to `false` for one like `rand()`, which chDB then evaluates for every row. As in
  DuckDB.NET, a function with parameters is pure by default and one without parameters is not.
- `BinaryStrings`: `String` arguments arrive as bytes, without the check that they hold valid UTF-8 that chDB makes
  otherwise. On by default for a function with a `byte[]` parameter; a `string` parameter then fails the query on a
  value that is not valid UTF-8.

chDB calls a function once per block of rows, from any of the threads that run the query and several at once, so
the function must be safe to call concurrently. It runs inside a query and must not call into chDB itself: a query, a
session or a function (un)registration from it, or from a task it starts, fails the query with an
`InvalidOperationException` instead of waiting for the query it runs in.

Unlike DuckDB.NET's functions, which belong to a connection, a function is registered for the process: every
session and stateless query calls it, including those opened later and after the engine restarts on another data
path, until `ChDb.DropScalarFunction` drops it. Its name must not be taken by a built-in or aggregate function or
by another user-defined one. A query that already uses a dropped function finishes with it, and the delegate is
released after that.

## chdb-tool

![NuGet Version](https://img.shields.io/nuget/vpre/chdb-tool)
![NuGet Downloads](https://img.shields.io/nuget/dt/chdb-tool)

This is a dotnet tool, running [chdb](https://doc.chdb.io) library.
Probably you better served using the clickhouse client and run `clickhouse local`, but maybe it is more useful in some cases.

### Installation

Requires .NET SDK 10.0 or later.

```bash
dotnet tool install --global chdb-tool
```

OS supported: linux, osx, windows (x64 only)
ARCH supported: x64, arm64

### Usage

Try any of this commands lines to see which output you get.

```bash
chdb
chdb --version
chdb --help
chdb "select version()"
chdb "select * from system.formats where is_output = 1" PrettyCompact
```

# Build

```bash
# downloads the library of the host platform, in the ChdbVersion of Directory.Build.props, into lib/<platform>/
# (on Windows, run it in Git Bash)
./update_libchdb.sh
# optionally specify explicit version and platform
./update_libchdb.sh v26.12.1-rc.1 linux-x86_64
dotnet build -c Release
dotnet test -c Release
dotnet pack src/chdb/chdb.csproj -c Release
# native packages, one per runtime identifier (expects lib/<platform>/libchdb.so, or libchdb.dll for win-x64)
dotnet pack src/chdb-runtime/chdb-runtime.csproj -c Release -p:RID=linux-x64
dotnet nuget add source ./nupkg --name chdb
dotnet tool update -g chdb-tool
chdb --version
```

## Authors

* [Andreas Vilinski](https://github.com/vilinski)
* [Auxten](https://github.com/auxten)
