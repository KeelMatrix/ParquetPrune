// Copyright (c) clast-project. All rights reserved.
// Adapted by KeelMatrix for bounded, internal footer projection.
// Licensed under the Apache License, Version 2.0. See licenses/EngineeredWood/LICENSE for license information.

namespace EngineeredWood.Parquet.Metadata;

/// <summary>
/// Describes a sorting column within a row group.
/// </summary>
internal readonly record struct SortingColumn(int ColumnIndex, bool Descending, bool NullsFirst);
