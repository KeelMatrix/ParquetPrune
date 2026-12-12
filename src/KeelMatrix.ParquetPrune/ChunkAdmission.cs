using EngineeredWood.Compression;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal static class ChunkAdmission
{
    internal static void Validate(FileMetaData meta, long bodyEnd, CancellationToken token)
    {
        var ranges = new List<(long Start, long End)>();
        for (int g = 0; g < meta.RowGroups.Count; g++)
        {
            var rg = meta.RowGroups[g];
            token.ThrowIfCancellationRequested();
            if (rg.Ordinal is short ordinal && ordinal != g) throw ParquetPruneException.Invalid();
            long raw = 0, compressed = 0;
            foreach (var c in rg.Columns)
            {
                var m = c.MetaData ?? throw new InvalidDataException("Missing metadata");
                var start = m.DictionaryPageOffset ?? m.DataPageOffset;
                long end = ValidatePages(m, start, bodyEnd);
                ColumnDeclarations.ValidateEncodings(m, end);
                if (end > start) ranges.Add((start, end));
                AddIndex(c.OffsetIndexOffset, c.OffsetIndexLength);
                AddIndex(c.ColumnIndexOffset, c.ColumnIndexLength);
                if (m.BloomFilterOffset != null && m.BloomFilterLength == null) throw new NotSupportedException();
                AddIndex(m.BloomFilterOffset, m.BloomFilterLength);
                raw = checked(raw + m.TotalUncompressedSize);
                compressed = checked(compressed + m.TotalCompressedSize);
            }
            if (raw != rg.TotalByteSize || (rg.TotalCompressedSize.HasValue && rg.TotalCompressedSize != compressed))
                throw ParquetPruneException.Invalid();
        }
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < ranges.Count; i++) if (ranges[i].Start < ranges[i - 1].End)
            throw new InvalidDataException("Overlapping chunk/index ranges");
        void AddIndex(long? start, int? length)
        {
            if (start is null && length is null) return;
            if (start is null || length is null || start < 4 || length <= 0 || start > bodyEnd || length > bodyEnd - start)
                throw new InvalidDataException("Index range outside body");
            ranges.Add((start.Value, checked(start.Value + length.Value)));
        }
    }

    private static long ValidatePages(ColumnMetaData column, long start, long bodyEnd)
    {
        // The value count already matches the group. No pages means no body
        // range, but encoding declarations and any separate indexes still apply.
        if (column.TotalCompressedSize == 0)
        {
            if (column.NumValues != 0 || column.TotalUncompressedSize != 0 ||
                column.DataPageOffset != 0 || column.DictionaryPageOffset.HasValue)
                throw ParquetPruneException.Invalid();
            return 0;
        }

        if (start < 4 || start > bodyEnd || column.TotalCompressedSize < 0 || column.TotalCompressedSize > bodyEnd - start ||
            column.TotalUncompressedSize <= 0 ||
            (column.Codec == CompressionCodec.Uncompressed && column.TotalUncompressedSize != column.TotalCompressedSize))
            throw ParquetPruneException.Invalid();

        long end = checked(start + column.TotalCompressedSize);
        bool dictionaryOnly = column.NumValues == 0 && column.DataPageOffset == 0 && column.DictionaryPageOffset.HasValue;
        if (!dictionaryOnly && (column.DataPageOffset >= end || column.DictionaryPageOffset >= column.DataPageOffset))
            throw ParquetPruneException.Invalid();
        return end;
    }
}
