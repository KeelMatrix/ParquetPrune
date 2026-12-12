# Changelog

This file records user-visible changes to ParquetPrune.

## [Unreleased]

## [0.1.0] - Planned

### Added

- .NET 10 stream API for physical projection of flat Parquet columns on Windows Server 2025 x64, Debian 13 x64 and macOS 15 arm64. [Platform support](README.md#platform-support)
- Pre-write checks of schema annotations, individual legacy and modern bounds, comparable ranges, value counts and chunk and row-group sizes for every column. Text bounds must contain complete UTF-8, decimal coefficients must fit their precision, and times of day must fall within the day. Stored and uncompressed sizes must fit the page headers implied by the footer.
- Byte-for-byte copying of selected compressed chunks and projection of files with a verified redundant Arrow schema.
- Width checks against logical ranges, ordered bounds and distinct counts, including whole-byte limits for binary data and complete UTF-8 values for text.
- FLOAT and DOUBLE distinct count checks across the full range of usable bounds, including adjacent values, signed zeros, infinities and known or omitted NaN counts.
- Preservation of optional bit lengths and empty row groups, including groups that mix page-free columns with dictionary-only columns.
