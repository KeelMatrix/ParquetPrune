// Copyright (c) clast-project. All rights reserved.
// Adapted by KeelMatrix for bounded, internal footer projection.
// Licensed under the Apache License, Version 2.0. See licenses/EngineeredWood/LICENSE for license information.

namespace EngineeredWood.Parquet.Metadata;

/// <summary>
/// Location and metadata of a column chunk within a row group.
/// </summary>
internal sealed class ColumnChunk
{
    /// <summary>File path if the column chunk is in an external file. Null means same file.</summary>
    public string? FilePath { get; init; }

    /// <summary>Byte offset of the column chunk in the file.</summary>
    public required long FileOffset { get; init; }

    /// <summary>Column metadata. May be null if stored in a separate metadata file.</summary>
    public ColumnMetaData? MetaData { get; init; }

    /// <summary>File offset of the chunk's <see cref="Metadata.OffsetIndex"/>, or null if it has none.</summary>
    public long? OffsetIndexOffset { get; init; }

    /// <summary>Size in bytes of the chunk's <see cref="Metadata.OffsetIndex"/>.</summary>
    public int? OffsetIndexLength { get; init; }

    /// <summary>File offset of the chunk's <see cref="Metadata.ColumnIndex"/>, or null if it has none.</summary>
    public long? ColumnIndexOffset { get; init; }

    /// <summary>Size in bytes of the chunk's <see cref="Metadata.ColumnIndex"/>.</summary>
    public int? ColumnIndexLength { get; init; }
}
