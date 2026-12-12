# KeelMatrix.ParquetPrune

Create a standalone Parquet file containing selected columns by copying their compressed chunks in a managed .NET stream operation. The .NET 10 library supports flat scalar files with UNCOMPRESSED, SNAPPY, GZIP or ZSTD chunks. Before writing, it checks every column, including discarded ones. It checks statistics against the column type, declared width, usable bounds and distinct count, and verifies space for page headers. It refuses nested schemas, retained decimal and temporal columns, and custom application metadata.

## Platform support

ParquetPrune 0.1.0 supports Windows Server 2025 x64, Debian 13 x64 and macOS 15 arm64 on .NET 10. Windows 11 x64 was not tested. The library uses managed .NET stream APIs and is expected to work on Windows 11 x64 with .NET 10.

## Install

```sh
dotnet add package KeelMatrix.ParquetPrune --version 0.1.0
```

## Quick Start

Download the three-row fixture into the working directory. [Sample Parquet file](https://github.com/KeelMatrix/ParquetPrune/raw/refs/heads/main/tests/Fixtures/removed-temporal-decimal-arrow.parquet)

```csharp
using KeelMatrix.ParquetPrune;

await using var source = File.OpenRead("removed-temporal-decimal-arrow.parquet");
await using var output = new FileStream("selected.parquet", FileMode.CreateNew, FileAccess.Write);
var result = await ParquetPruner.PruneAsync(source, output, ["id", "name"]);
Console.WriteLine($"{result.RowCount} rows in {result.OutputBytes} bytes");
```

Names are ordinal and case-sensitive. Columns keep their source order. Use stable, disjoint, seekable streams with exclusive access to their positions. The destination must start empty at position zero. The caller owns both streams. File, selection and limit refusals precede all output. A width that contradicts observed values or the distinct count produces `InvalidFile`. A loose bound may exceed the width if enough legal values still fit.

For FLOAT and DOUBLE, the distinct count must fit the representable values between usable bounds and any possible NaNs. For example, a FLOAT range from 1 to the next FLOAT above it permits two values when the NaN count is zero. Declaring three produces `InvalidFile` even if you drop this column. With no NaN count, a NaN could be the third value. [Floating-point count examples](https://github.com/KeelMatrix/ParquetPrune/blob/main/docs/file-profile.md#float-and-double-distinct-counts)

Discard partial output if copying fails or is cancelled. [Troubleshooting](https://github.com/KeelMatrix/ParquetPrune/blob/main/docs/file-profile.md#troubleshooting)

The source must contain a complete file at offset zero. The operation reads the magic bytes, footer and selected chunks. It copies pages without verifying their contents. This example produces `id,name` in source order and keeps all three rows. The new footer preserves selected schema fields, optional bit lengths, row groups, statistics and encoding statistics. Empty groups keep their positions even when some columns have no pages. The footer records a new writer identity and omits application metadata, optional indexes, Bloom filters, sorting hints and size statistics. [File profile, refusal guidance and staging](https://github.com/KeelMatrix/ParquetPrune/blob/main/docs/file-profile.md)
