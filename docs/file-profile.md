# Supported file profile for 0.1.0

A complete source has PAR1 at both ends, FileMetaData version 1 or 2, an unannotated flat root and unique leaf names. Names use ordinal comparison, including case and Unicode composition. Select 1–1,024 distinct nonempty names. Keeping all columns still normalizes the footer.

When present, the column-order list must contain one type-defined entry per leaf. A legacy-only DECIMAL annotation on a discarded field must specify both precision and scale, including an explicit zero scale when applicable.

| Leaf | Retain or discard |
| --- | --- |
| BOOLEAN, FLOAT, DOUBLE | Required or optional |
| INT32, INT64 | Signed or unsigned integers. INT32 carries 8, 16 or 32 bits and INT64 carries 64 bits. Modern and legacy annotations must agree when both appear. |
| BYTE_ARRAY | Raw binary or UTF8 STRING |
| FIXED_LEN_BYTE_ARRAY | Raw binary with width 1–65,536 |
| DECIMAL, DATE, TIME, TIMESTAMP, INT96 and flat Arrow Duration | Discard only |

## Column widths

For FIXED_LEN_BYTE_ARRAY, `type_length` gives the required byte count. For other leaves it optionally limits the bits per value. A bit count must be positive and fit the resolved integer or physical type. The limits are 1 for BOOLEAN, 32 for FLOAT, 64 for DOUBLE and 96 for INT96. For BYTE_ARRAY the limit can be any value from 1 to 2,147,483,647 bits. Projection keeps each selected field's length and original statistics encoding.

The library checks every column in each row group before selecting columns. A contradiction produces `InvalidFile` with an empty destination, even when the caller drops that column. For example, an INT32 with a three-bit limit still has four-byte statistics. A signed INT32 or DATE can hold −4 through 3 in those bits, an unsigned integer can hold 0 through 7, and a TIME can hold 0 through 3. An exact maximum of 100 contradicts all three declarations.

- Integer values must fit the signed or unsigned width, the logical range and all usable bounds. The same signed width check applies to integer-backed DECIMAL coefficients, dates and time ticks, including Arrow Duration on INT64.
- For variable binary and STRING, only whole bytes fit. An eight-bit limit admits the empty value plus 256 single bytes for raw binary or 128 single-byte UTF-8 characters for text. With fewer than eight bits only the empty value fits. Fixed binary requires exactly the given number of bytes.
- For binary DECIMAL, each distinct numeric coefficient must fit both the available signed bytes and the precision. A coefficient needs at least one byte, so a sub-byte limit permits only nulls or an empty group.
- For FLOAT, DOUBLE and INT96, a limit of `b` bits permits at most `2^b` distinct codes. The library does not infer a shorter floating-point format or a time interpretation for INT96.

## Row groups and metadata

The source can have zero row groups. Projection keeps every group, including consecutive empty groups. Within a zero-row group, a column can have no pages, just a dictionary, or stored pages describing zero values.

- A page-free column has zero values, zero stored and uncompressed bytes, a zero data offset, no dictionary offset and no positive page counts. It contributes no bytes to the output body.
- A dictionary-only column has a zero data offset and a stored dictionary region. Projection copies that region and updates its offset.
- A column with a data page needs a valid data offset and space for the declared pages, even when it has no values.

All columns, including discarded ones, must have internal chunks with the declared type, single-name path and row-group value count. Every stored chunk and optional index range must fit in the file body and be disjoint. Index checks also apply to page-free columns. A Bloom filter needs both an offset and a length. Unsupported codecs, external column files, repeated or nested fields, symbol-table pages, index pages, encryption and unknown structural metadata cause refusal. Supported page encodings are the known Parquet values 0–9 except GROUP_VAR_INT. The library copies pages without decoding or checking their payload or CRC.

File application metadata can be absent or contain one `ARROW:schema` value. Its schema-only IPC message must be little-endian V4/V5 with flat fields. Field names, order and nullability must agree everywhere and retained types must have equivalent scalar semantics. Schema, message and field custom metadata, features, logical dictionaries and child fields are outside the profile. Column key/value metadata is refused.

## Statistics and bounds

Before writing, the library checks declarations for every retained and discarded column. Modern and legacy annotations must agree with each other and the physical type. Conflicting declarations produce `InvalidFile`. Each supplied legacy or modern bound must have a valid representation for its column type, even if it is the only bound, is inexact, or has no declared column order.

- Integer bounds must use the physical statistics size and fit the resolved logical type and signedness. Binary bounds can contain arbitrary bytes. Fixed-length bounds must match the declared byte width.
- STRING bounds, including shortened bounds, must contain complete UTF-8. Empty text is valid. Comparisons use the original bytes without Unicode normalization.
- A DECIMAL coefficient must have at most the declared number of decimal digits before applying the scale. Binary coefficients use signed big-endian bytes and need at least one byte, including for zero. Leading sign extension preserves the value.
- TIME values run from midnight inclusive to the next midnight exclusive in the declared unit. DATE, TIMESTAMP and duration ticks admit their full signed physical range unless a bit limit narrows it. INT96 endpoints require twelve bytes and supply no chronological ordering evidence.

Comparable legacy extrema are observed values and use signed physical order. Modern bounds use the declared type order, including unsigned byte order for binary and STRING. DECIMAL comparisons use the numeric coefficient. With a column order, each modern bound constrains its own side of the range. Only an explicit true exactness flag requires that endpoint to occur. Without a column order, modern endpoints supply no range or additional observations. An explicitly exact endpoint must still have a matching value field. For integer and byte storage, that endpoint must fit the width even without a declared order.

Loose binary and string bounds can enclose a value without either endpoint occurring. A loose modern bound can extend outside the storage limit when enough legal values remain. For example, with one byte available and type order declared, the inclusive text range `ab` through `b` permits only `b`. A distinct count of two contradicts that range. The range `ab` through `az` permits no one-byte value.

Different observed values need separate non-null rows. A declared distinct count must accommodate those observations and fit the available rows and possible values, even if no bounds are present. A known positive non-null count requires at least one value. When the null count is absent, an optional column with no bounds and zero distinct values can be entirely null. Empty and known all-null groups cannot supply bounds or positive distinct counts.

### FLOAT and DOUBLE distinct counts

Consider three non-null FLOAT values with usable bounds of 1 and the next representable FLOAT above 1. If the footer declares zero NaNs, there are only two possible values. A distinct count of three produces `InvalidFile` before any write, even if the caller drops the column. If the writer omitted the NaN count, a NaN could be the third value.

For each column chunk, the library combines the following constraints.

- Bounds use four bytes for FLOAT and eight for DOUBLE, regardless of the bit limit. The tightest usable lower and upper bounds define an inclusive range. A missing side extends to the corresponding infinity. For example, a lower bound of positive infinity leaves only positive infinity among non-NaN values.
- Every observed extremum must fit that range. The library counts the representable values in the column's own format, including subnormal values and infinities. Both zero signs fit whenever the range includes zero. They can count as two distinct encodings but require only one observation.
- An explicit `nan_count` rules out NaN endpoints. With no count, a NaN endpoint provides no observation or ordering evidence. The other bounds still apply. Any supplied endpoint requires a non-null row and, when the count is known, room for a non-NaN value.
- Known NaNs occupy non-null rows. A positive count requires at least one distinct NaN. Each NaN row can add at most one distinct encoding. Remaining non-null rows can contribute only values in the range. With unknown `nan_count`, NaNs can still add distinct values up to the number of available rows and possible NaN encodings.
- The declared bit limit caps the combined distinct count. Even when `distinct_count` is absent, the required observations and known NaNs must fit the available rows and codes.

These checks detect contradictions in the footer. They do not verify that the pages contain the declared values.

## Chunk sizes and output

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
| `ParquetPruneException.Error == InvalidFile` | Obtain a consistent, complete export. Check widths, logical types, bounds and counts on discarded columns too. For FLOAT and DOUBLE, compare the distinct count with the [available values and NaN count](#float-and-double-distinct-counts). |
| `UnsupportedProfile` | Use a reader that supports the declared feature, or export a file within this profile. |
| `LimitExceeded` | Check the limits above. Split or reduce the source at its writer. |
| Cancellation or stream I/O failure | Discard the staging output. Resolve the cancellation or storage error before retrying with a fresh destination. |

Controlled admission errors precede the first destination write. Cancellation is observed during admission and copying. Both streams remain open on every outcome.

Changes to supported files or refusal behavior require updated compatibility fixtures, comparisons with both independent readers, and a changelog entry for consumers. [Contributor instructions](../CONTRIBUTING.md)
