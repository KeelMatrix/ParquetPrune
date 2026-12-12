using System.Buffers.Binary;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

/// <summary>Projects supported flat Parquet files by copying the selected compressed chunks.</summary>
public static class ParquetPruner
{
    internal const long MaxFileBytes = 1L << 40;
    internal const int MaxFooterBytes = 8 << 20;
    private static ReadOnlyMemory<byte> Magic { get; } = "PAR1"u8.ToArray();

    /// <summary>Writes a standalone projection in the original schema order. Give the operation exclusive access
    /// to both stream positions until it completes. Both streams remain open.</summary>
    /// <remarks>Before writing, the operation checks every column, including discarded columns, for consistent types,
    /// widths, statistics bounds and distinct counts. It verifies space for page headers. A loose bound can exceed
    /// the width when enough legal values remain. Contradictory widths produce <see cref="ParquetPruneError.InvalidFile"/>.
    /// For FLOAT and DOUBLE, it checks the distinct count against representable values within all usable bounds,
    /// possible NaNs and available non-null rows. An omitted NaN count leaves room for NaNs. An impossible count
    /// produces <see cref="ParquetPruneError.InvalidFile"/> even for a discarded column.
    /// It preserves optional bit lengths and empty row groups. Columns with no pages contribute no body bytes.
    /// It copies selected compressed chunks without decoding their page contents.</remarks>
    /// <param name="source">A stable, readable and seekable stream containing a complete file at offset zero.</param>
    /// <param name="destination">An empty writable and seekable stream positioned at zero with separate backing storage.</param>
    /// <param name="columnsToKeep">One to 1,024 distinct exact column names, compared ordinally.</param>
    /// <param name="cancellationToken">Cancels metadata processing or copying. Copy-stage cancellation may leave partial output.</param>
    /// <returns>Counts and lengths for the completed projection.</returns>
    /// <exception cref="ArgumentException">The stream capabilities, initial destination state or column selection are invalid.</exception>
    /// <exception cref="ParquetPruneException">Admission refused the input before any output was written.</exception>
    /// <exception cref="IOException">The underlying stream failed. Discard partial output.</exception>
    public static async Task<ParquetPruneResult> PruneAsync(Stream source, Stream destination,
        IReadOnlyList<string> columnsToKeep, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(columnsToKeep);
        if (!source.CanSeek || !source.CanRead)
            throw new ArgumentException("A readable seekable source is required.", nameof(source));
        if (ReferenceEquals(source, destination) || !destination.CanSeek || !destination.CanWrite ||
            destination.Length != 0 || destination.Position != 0)
            throw new ArgumentException("An empty, separate, writable seekable destination at position zero is required.", nameof(destination));
        int count = columnsToKeep.Count;
        if (count is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(columnsToKeep), "Select one to 1,024 columns.");
        var keep = new HashSet<string>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string name = columnsToKeep[i];
            if (string.IsNullOrEmpty(name) || name.Length > 4096 || !keep.Add(name))
                throw new ArgumentException("Column names must be distinct, nonempty names in the input schema.", nameof(columnsToKeep));
        }

        cancellationToken.ThrowIfCancellationRequested();
        long length = source.Length;
        if (length > MaxFileBytes) throw ParquetPruneException.Limit();
        if (length < 12) throw ParquetPruneException.Invalid();
        var tail = new byte[8];
        source.Position = 0;
        await ReadMetadataAsync(source, tail.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
        CheckMagic(tail.AsSpan(0, 4));
        source.Position = length - 8;
        await ReadMetadataAsync(source, tail, cancellationToken).ConfigureAwait(false);
        CheckMagic(tail.AsSpan(4));
        uint footerLength = BinaryPrimitives.ReadUInt32LittleEndian(tail);
        if (footerLength > MaxFooterBytes) throw ParquetPruneException.Limit();
        if (footerLength == 0 || footerLength > length - 12) throw ParquetPruneException.Invalid();
        long bodyEnd = length - 8 - footerLength;
        source.Position = bodyEnd;
        var inputFooter = new byte[footerLength];
        await ReadMetadataAsync(source, inputFooter, cancellationToken).ConfigureAwait(false);

        var plan = ProjectionPlan.Create(inputFooter, keep, length, bodyEnd, cancellationToken);
        BinaryPrimitives.WriteInt32LittleEndian(tail, plan.Footer.Length);
        var buffer = new byte[64 * 1024];
        await WriteAsync(destination, Magic, cancellationToken).ConfigureAwait(false);
        foreach (var (start, size) in plan.Chunks)
        {
            source.Position = start;
            long remaining = size;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                await WriteAsync(destination, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }
        }
        await WriteAsync(destination, plan.Footer, cancellationToken).ConfigureAwait(false);
        await WriteAsync(destination, tail, cancellationToken).ConfigureAwait(false);
        return plan.Result;
    }

    private static void CheckMagic(ReadOnlySpan<byte> bytes)
    {
        if (bytes.SequenceEqual("PARE"u8)) throw new ParquetPruneException(ParquetPruneError.UnsupportedProfile);
        if (!bytes.SequenceEqual("PAR1"u8)) throw ParquetPruneException.Invalid();
    }

    private static async ValueTask ReadMetadataAsync(Stream source, Memory<byte> bytes, CancellationToken token)
    {
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int read = await source.ReadAsync(bytes, token).ConfigureAwait(false);
            if (read == 0) throw ParquetPruneException.Invalid();
            bytes = bytes[read..];
        }
    }

    private static ValueTask WriteAsync(Stream destination, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return destination.WriteAsync(bytes, token);
    }
}
