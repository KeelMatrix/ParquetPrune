# KeelMatrix.ParquetPrune

Create a standalone Parquet file containing selected columns by copying their compressed chunks in a managed .NET stream operation. The .NET 10 library supports flat scalar files with UNCOMPRESSED, SNAPPY, GZIP or ZSTD chunks. It verifies supported metadata and refuses nested schemas, retained decimal and temporal columns, and custom application metadata.

## Install

```sh
dotnet add package KeelMatrix.ParquetPrune --version 0.1.0
```

## Quick Start

```csharp
using KeelMatrix.ParquetPrune;

await using var source = File.OpenRead("input.parquet");
await using var output = new FileStream("selected.parquet", FileMode.CreateNew, FileAccess.Write);
var result = await ParquetPruner.PruneAsync(source, output, ["id", "name"]);
Console.WriteLine($"{result.RowCount} rows in {result.OutputBytes} bytes");
```

Names are ordinal and case-sensitive. Columns keep their source order. Use stable, disjoint, seekable streams with exclusive access to their positions. The destination must start empty at position zero. The caller owns both streams. File, selection and limit refusals precede all output. Discard partial output if copying fails or is cancelled.

The output preserves selected compressed chunks, scalar semantics, row groups and column statistics. File and application metadata, optional indexes and Bloom filters are omitted. [File profile, resource limits and staging](https://github.com/KeelMatrix/ParquetPrune/blob/main/docs/file-profile.md) · [Sample file](https://github.com/KeelMatrix/ParquetPrune/blob/main/tests/Fixtures/removed-temporal-decimal-arrow.parquet)
