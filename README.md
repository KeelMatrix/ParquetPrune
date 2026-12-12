# KeelMatrix.ParquetPrune

![Status: Unreleased](https://img.shields.io/badge/Status-Unreleased-yellow)

Create a standalone Parquet file containing selected columns by copying their compressed chunks in a managed .NET stream operation. Use it when a consumer needs a smaller physical file and the retained data must keep its original encoding, compression and row-group boundaries. Projection preserves optional bit lengths and keeps empty row groups, including columns with no pages.

> [!IMPORTANT]
> This project is currently under active development and has not yet
> been released. The NuGet package is not available at this time.
> Installation instructions are provided in anticipation of the first
> public release.

## Platform support

ParquetPrune 0.1.0 supports Windows Server 2025 x64, Debian 13 x64 and macOS 15 arm64 on .NET 10. Windows 11 x64 was not tested. The library uses managed .NET stream APIs and is expected to work on Windows 11 x64 with .NET 10.

## Installation (Coming Soon)

```sh
dotnet add package KeelMatrix.ParquetPrune --version 0.1.0
```

Give the library a standalone unencrypted flat file and the exact names of the scalar columns to keep. Supported codecs are UNCOMPRESSED, SNAPPY, GZIP and ZSTD. Nested schemas, retained temporal or decimal values, and application metadata other than a verified redundant Arrow schema are refused. Before writing, the library checks every column, including discarded ones. It checks statistics against the column type, declared width, usable bounds and distinct count, and verifies space for page headers. Review the type and metadata rules and fixed limits before accepting input. [Supported file profile](docs/file-profile.md)

## Quick Start

The sample file contains three rows and four columns. Keeping `name` and `id` produces two columns in their original order, `id` followed by `name`. [Download the sample Parquet file](tests/Fixtures/removed-temporal-decimal-arrow.parquet)

```csharp
using KeelMatrix.ParquetPrune;

await using var source = File.OpenRead("removed-temporal-decimal-arrow.parquet");
await using var output = new FileStream("selected.parquet", FileMode.CreateNew, FileAccess.Write);
ParquetPruneResult result = await ParquetPruner.PruneAsync(source, output, ["name", "id"]);
Console.WriteLine($"{result.RowCount} rows, {result.OutputColumnCount} columns");
```

Reading the result with PyArrow yields the rows below.

| id | name |
| --- | --- |
| 1 | a |
| null | b |
| 3 | null |

Supply separate backing storage, a readable seekable source containing a complete file at offset zero, and an empty writable seekable destination positioned at zero. Keep the source stable and grant the operation exclusive access to both positions. It reads the magic bytes, footer and selected compressed chunks, leaves both streams open, and finishes at the end of the destination.

Check the stream setup and selected names on an argument error. A file refusal leaves the destination empty. For example, a three-bit date column with an exact maximum of 100 produces `InvalidFile` even when you keep only another column. A FLOAT column bounded by 1 and the next FLOAT above it also fails if it declares three distinct values and zero NaNs. An omitted NaN count leaves room for a third value. [Floating-point count examples](docs/file-profile.md#float-and-double-distinct-counts)

Obtain a consistent export on `InvalidFile`, use a reader that supports the feature on `UnsupportedProfile`, or supply a smaller file on `LimitExceeded`. Once copying begins, discard partial output on cancellation or a stream failure. Publish only after success. [Troubleshooting](docs/file-profile.md#troubleshooting) · [Staging and cleanup example](docs/file-profile.md#staging-and-cleanup)

## Privacy and security

The operation uses caller-supplied streams and memory. The caller controls all storage and publication. Data-page contents, checksums and eventual removal of the original file remain the caller's responsibility. [Privacy](PRIVACY.md) · [Security](SECURITY.md)

## Development

The interoperability suite checks retained chunk hashes and decoded values with PyArrow and Parquet.Net. It also compares PyArrow equality filters with filtering fully decoded rows. [Build and test instructions](CONTRIBUTING.md) · [Changes](CHANGELOG.md)

## License

KeelMatrix code uses MIT. The adapted EngineeredWood metadata code uses Apache-2.0. [MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
