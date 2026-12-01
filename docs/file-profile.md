# Supported file profile for 0.1.0

A complete source has PAR1 at both ends, FileMetaData version 1 or 2, an unannotated flat root and unique leaf names. Names use ordinal comparison, including case and Unicode composition. Select 1–1,024 distinct nonempty names. Keeping all columns still normalizes the footer.

When present, the column-order list must contain one type-defined entry per leaf. A legacy-only DECIMAL annotation on a discarded field must specify both precision and scale, including an explicit zero scale when applicable.

| Leaf | Retain or discard |
| --- | --- |
| BOOLEAN, FLOAT, DOUBLE | Required or optional |
| INT32, INT64 | Signed or unsigned 8/16/32/64-bit integers with matching width, physical type, logical and legacy annotations |
| BYTE_ARRAY | Raw binary or UTF8 STRING |
| FIXED_LEN_BYTE_ARRAY | Raw binary with width 1–65,536 |
| DECIMAL, DATE, TIME, TIMESTAMP, INT96 and flat Arrow Duration | Discard only |

The source can have zero row groups or an empty dictionary-only group. All columns, including discarded ones, must have internal chunks with the declared type, single-name path and row-group value count. Every declared chunk and optional index range must fit in the file body, be disjoint, and include its declared pages. A Bloom filter needs both an offset and a length. Unsupported codecs, external column files, repeated or nested fields, symbol-table pages, index pages, encryption and unknown structural metadata cause refusal. Supported page encodings are the known Parquet values 0–9 except GROUP_VAR_INT. The library copies pages without decoding or checking their payload or CRC.

File application metadata can be absent or contain one `ARROW:schema` value. Its schema-only IPC message must be little-endian V4/V5 with flat fields. Field names, order and nullability must agree everywhere and retained types must have equivalent scalar semantics. Schema, message and field custom metadata, features, logical dictionaries and child fields are outside the profile. Column key/value metadata is refused.

Before writing, the library checks declarations for every retained and discarded column. Modern and legacy annotations must agree with each other and the physical type. Conflicting declarations produce `InvalidFile`. Each supplied legacy or modern bound must have a valid representation for its column type, even if it is the only bound, is inexact, or has no declared column order.

- Integer bounds must fit the declared width and signedness. Binary bounds can contain arbitrary bytes. Fixed-length bounds must match the declared byte width.
- STRING bounds, including shortened bounds, must contain complete UTF-8. Empty text is valid. Comparisons use the original bytes without Unicode normalization.
- A DECIMAL coefficient must have at most the declared number of decimal digits before applying the scale. Binary coefficients use signed big-endian bytes and need at least one byte, including for zero. Leading sign extension preserves the value.
- TIME values run from midnight inclusive to the next midnight exclusive in the declared unit. DATE, TIMESTAMP and unannotated duration ticks admit their full physical integer range. INT96 endpoints require twelve bytes and supply no chronological ordering evidence.

Usable legacy extrema represent observed values in signed order. With a declared column order, modern lower and upper bounds constrain those observations, even when the bounds are inexact. An explicitly exact modern endpoint also represents an observed value. Observed values must fit the applicable ranges, the available non-null slots and any declared distinct count. Without a column order, the reader cannot infer a range from the modern endpoints.

For FLOAT and DOUBLE, known NaNs occupy non-null slots. With a NaN count of zero, equal bounds at an ordinary nonzero value permit one distinct value. A zero interval can contain both signed zeros, and an omitted NaN count leaves room for NaNs. With an explicit NaN count, a NaN endpoint is malformed. With no NaN count, a NaN endpoint supplies no ordering evidence. Binary and string bounds can enclose a value without either endpoint occurring.

Each group's byte totals must match its chunks, and a supplied ordinal must match the group's zero-based index. An UNCOMPRESSED chunk must declare equal stored and uncompressed sizes. Page encodings must agree with the physical type, page role and chunk encodings. Both sizes must accommodate the page headers implied by the value count and offsets, including when the writer omits page counts. Each dictionary header needs at least 13 bytes. A required data header needs at least 17 bytes, or 21 for an explicitly counted V2 page. Supplied counts must account for the required page roles, and all counted headers must fit. Dictionary and data headers must also fit before and after the first data offset respectively. For an empty dictionary-only chunk, the entire stored region belongs to the dictionary.

The projected file keeps selected fields, field IDs, nullability, annotations, compressed chunk bytes, row ordering and groups, column orders where present, statistics and encoding statistics. Its footer omits application metadata, page and offset indexes, Bloom filters, sorting hints and redundant size statistics. Its writer identity is `KeelMatrix.ParquetPrune 0.1.0`.

| Resource | Maximum |
| --- | ---: |
| Source or computed output | 1 TiB |
| Encoded footer | 8 MiB |
| Leaves / row groups / chunks | 1,024 / 4,096 / 16,384 |
| Thrift depth / constructed structs | 8 / 131,072 |
| Elements per metadata list / total | 4,097 / 262,144 |
| Bytes per metadata binary field / total | 2 MiB / 8 MiB |
| Arrow Base64 characters / decoded IPC bytes | 1,400,000 / 1 MiB |
| UTF-8 bytes per field name | 4 KiB |

The copy buffer is 64 KiB. Metadata objects, the encoded footer, runtime and caller streams also consume memory. The input stream's ending position is unspecified. Success leaves the destination positioned at `OutputBytes`.

## Staging and cleanup

Use a staging path on storage you control. This example uses a new file beside the intended output and closes it before publication. An existing final file causes the move to fail. Choose cleanup and durability rules appropriate to the filesystem.

```csharp
using KeelMatrix.ParquetPrune;

static async Task ProjectAsync(Stream source, string finalPath, CancellationToken token)
{
    var stagingPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
    var staging = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write);
    try
    {
        await using (staging)
        {
            await ParquetPruner.PruneAsync(source, staging, ["id", "name"], token);
        }
        File.Move(stagingPath, finalPath);
    }
    catch
    {
        File.Delete(stagingPath);
        throw;
    }
}
```

## Troubleshooting

| Failure | Caller action |
| --- | --- |
| Argument error | Check the exact column names, distinct backing storage, stream capabilities and initial destination length and position. |
| `ParquetPruneException.Error == InvalidFile` | Obtain a consistent, complete export from the source writer. |
| `UnsupportedProfile` | Use a reader that supports the declared feature, or export a file within this profile. |
| `LimitExceeded` | Check the limits above. Split or reduce the source at its writer. |
| Cancellation or stream I/O failure | Discard the staging output. Resolve the cancellation or storage error before retrying with a fresh destination. |

Controlled admission errors precede the first destination write. Cancellation is observed during admission and copying. Both streams remain open on every outcome.

Changes to supported files or refusal behavior require updated compatibility fixtures, comparisons with both independent readers, and a changelog entry for consumers. [Contributor instructions](../CONTRIBUTING.md)
