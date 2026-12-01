# Changelog

This file records user-visible changes to ParquetPrune.

## [Unreleased]

## [0.1.0] - Planned

### Added

- .NET 10 stream API for physical projection of flat Parquet columns.
- Pre-write checks of schema, chunk ranges, group totals, statistics and encoding declarations, including discarded columns.
- Byte-for-byte copying of selected compressed chunks and projection of files with a verified redundant Arrow schema.
