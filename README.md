# KeelMatrix.ParquetPrune

Create a standalone Parquet file containing selected columns by copying their compressed chunks in a managed .NET stream operation. Use it when a consumer needs a smaller physical file and the retained data must keep its original encoding, compression and row-group boundaries.

## Install

```sh
dotnet add package KeelMatrix.ParquetPrune --version 0.1.0
```

The library targets .NET 10. Give it a standalone unencrypted flat file and the exact names of the scalar columns to keep. Supported codecs are UNCOMPRESSED, SNAPPY, GZIP and ZSTD. Nested schemas, retained temporal or decimal values, and application metadata other than a verified redundant Arrow schema are refused. Review the type and metadata rules and fixed limits before accepting input. [Supported file profile](docs/file-profile.md)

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

Supply separate backing storage, a readable seekable source, and an empty writable seekable destination positioned at zero. Keep the source stable and grant the operation exclusive access to both positions. It reads the complete file from offset zero, leaves both streams open, and finishes at the end of the destination.

Duplicate or missing selected names produce an argument error. A controlled file refusal reports `InvalidFile`, `UnsupportedProfile`, or `LimitExceeded` through `ParquetPruneException.Error` and leaves the destination empty. Once writing begins, cancellation or a stream failure can leave partial output. Publish the result only after success. [Staging and cleanup example](docs/file-profile.md#staging-and-cleanup)

## Privacy and security

The operation uses caller-supplied streams and memory. The caller controls all storage and publication. Data-page contents, checksums and eventual removal of the original file remain the caller's responsibility. [Privacy](PRIVACY.md) · [Security](SECURITY.md)

## Development

The interoperability suite checks retained chunk hashes and decoded values with PyArrow and Parquet.Net. [Build and test instructions](CONTRIBUTING.md) · [Changes](CHANGELOG.md)

## License

KeelMatrix code uses MIT. The adapted EngineeredWood metadata code uses Apache-2.0. [MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
