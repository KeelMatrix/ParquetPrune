// Copyright (c) clast-project. All rights reserved.
// Adapted by KeelMatrix for bounded, internal footer projection.
// Licensed under the Apache License, Version 2.0. See licenses/EngineeredWood/LICENSE for license information.

namespace EngineeredWood.Parquet;

/// <summary>
/// Exception thrown when a Parquet file is malformed or contains unexpected data.
/// </summary>
internal sealed class ParquetFormatException : Exception
{
    public ParquetFormatException(string message) : base(message) { }

    public ParquetFormatException(string message, Exception innerException)
        : base(message, innerException) { }
}
