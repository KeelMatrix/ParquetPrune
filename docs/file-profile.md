# Supported file profile

A complete source has PAR1 at both ends, FileMetaData version 1 or 2, an unannotated flat root and unique leaf names. Names use ordinal comparison, including case and Unicode composition. Select 1–1,024 distinct nonempty names. Keeping all columns still normalizes the footer.

| Leaf | Retain or discard |
| --- | --- |
| BOOLEAN, FLOAT, DOUBLE | Required or optional |
| INT32, INT64 | Signed or unsigned 8/16/32/64-bit integers with matching width, physical type, logical and legacy annotations |
| BYTE_ARRAY | Raw binary or UTF8 STRING |
| FIXED_LEN_BYTE_ARRAY | Raw binary with width 1–65,536 |
| DECIMAL, DATE, TIME, TIMESTAMP, INT96 and flat Arrow Duration | Discard only |

The source can have zero row groups or an empty dictionary-only group. All columns, including discarded ones, must have internal chunks with the declared type, single-name path and row-group value count. Every declared chunk and optional index range must fit in the file body, be disjoint, and include its declared pages. A Bloom filter needs both an offset and a length. Unsupported codecs, external column files, repeated or nested fields, symbol-table pages, index pages, encryption and unknown structural metadata cause refusal. Supported page encodings are the known Parquet values 0–9 except GROUP_VAR_INT. The library copies pages without decoding or checking their payload or CRC.

File application metadata can be absent or contain one `ARROW:schema` value. Its schema-only IPC message must be little-endian V4/V5 with flat fields. Field names, order and nullability must agree everywhere and retained types must have equivalent scalar semantics. Schema, message and field custom metadata, features, logical dictionaries and child fields are outside the profile. Column key/value metadata is refused.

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

Missing names or invalid streams produce argument errors. A malformed file, unsupported feature or protective limit yields a bounded `ParquetPruneException` before the first write. The package observes the caller's cancellation token before metadata processing, during bounded loops and before asynchronous copying. Caller I/O errors propagate. A failure or cancellation during copying can leave a partial file. The caller controls retries, stream lifetime, publication, cleanup and retention.
