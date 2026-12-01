using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal sealed record ProjectionPlan(List<(long Start, long Size)> Chunks, byte[] Footer, ParquetPruneResult Result)
{
    internal static ProjectionPlan Create(byte[] footer, HashSet<string> keep, long inputBytes, long bodyEnd, CancellationToken token)
    {
        try
        {
            var input = MetadataDecoder.DecodeFileMetaData(footer, token);
            ProfileGate.Validate(input, keep, token);
            ChunkAdmission.Validate(input, bodyEnd, token);
            var indices = Enumerable.Range(0, input.Schema.Count - 1).Where(i => keep.Contains(input.Schema[i + 1].Name)).ToArray();
            if (indices.Length != keep.Count)
                throw new MissingColumnException();

            var ranges = new List<(long, long)>();
            var groups = new List<RowGroup>(input.RowGroups.Count);
            long position = 4;
            foreach (var group in input.RowGroups)
            {
                var columns = new List<ColumnChunk>(indices.Length);
                long raw = 0, compressed = 0;
                foreach (int index in indices)
                {
                    token.ThrowIfCancellationRequested();
                    var m = group.Columns[index].MetaData!;
                    long start = m.DictionaryPageOffset ?? m.DataPageOffset;
                    long delta = position - start;
                    ranges.Add((start, m.TotalCompressedSize));
                    columns.Add(new ColumnChunk
                    {
                        FileOffset = 0,
                        MetaData = new ColumnMetaData
                        {
                            Type = m.Type,
                            PathInSchema = m.PathInSchema,
                            Encodings = m.Encodings,
                            Codec = m.Codec,
                            NumValues = m.NumValues,
                            TotalUncompressedSize = m.TotalUncompressedSize,
                            TotalCompressedSize = m.TotalCompressedSize,
                            Statistics = m.Statistics,
                            EncodingStats = m.EncodingStats,
                            DataPageOffset = m.DataPageOffset == 0 ? 0 : checked(m.DataPageOffset + delta),
                            DictionaryPageOffset = checked(m.DictionaryPageOffset + delta)
                        }
                    });
                    position = checked(position + m.TotalCompressedSize);
                    raw = checked(raw + m.TotalUncompressedSize);
                    compressed = checked(compressed + m.TotalCompressedSize);
                }
                groups.Add(new RowGroup
                {
                    Columns = columns,
                    NumRows = group.NumRows,
                    Ordinal = group.Ordinal,
                    TotalByteSize = raw,
                    TotalCompressedSize = compressed
                });
            }
            var projected = new FileMetaData
            {
                Schema = new[] { new SchemaElement { Name = input.Schema[0].Name, NumChildren = indices.Length } }
                    .Concat(indices.Select(i => input.Schema[i + 1])).ToArray(),
                RowGroups = groups,
                NumRows = input.NumRows,
                Version = input.Version,
                ColumnOrders = input.ColumnOrders == null ? null : indices.Select(i => input.ColumnOrders[i]).ToArray(),
                CreatedBy = "KeelMatrix.ParquetPrune 0.1.0"
            };
            var encoded = MetadataEncoder.EncodeFileMetaData(projected, cancellationToken: token);
            long outputLength = OutputLength(position, encoded.Length);
            return new(ranges, encoded, new(input.NumRows, groups.Count, input.Schema.Count - 1, indices.Length,
                inputBytes, outputLength));
        }
        catch (MissingColumnException)
        {
            throw new ArgumentException("A selected column is missing from the input schema.", "columnsToKeep");
        }
        catch (NotSupportedException) { throw new ParquetPruneException(ParquetPruneError.UnsupportedProfile); }
        catch (Exception error) when (error is ParquetFormatException or InvalidDataException or FormatException or
            OverflowException or ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw ParquetPruneException.Invalid();
        }
    }

    internal static long OutputLength(long bodyEnd, int footerBytes)
    {
        if (bodyEnd > ParquetPruner.MaxFileBytes - 8 - footerBytes) throw ParquetPruneException.Limit();
        return bodyEnd + footerBytes + 8;
    }

    private sealed class MissingColumnException : Exception;
}
