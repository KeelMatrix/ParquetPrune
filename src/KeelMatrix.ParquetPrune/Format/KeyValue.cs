// Copyright (c) clast-project. All rights reserved.
// Adapted by KeelMatrix for bounded, internal footer projection.
// Licensed under the Apache License, Version 2.0. See licenses/EngineeredWood/LICENSE for license information.

namespace EngineeredWood.Parquet.Metadata;

/// <summary>
/// A key-value pair from the file metadata.
/// </summary>
internal readonly record struct KeyValue(string Key, string? Value);
