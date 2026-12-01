# Changelog

This file records user-visible changes to ParquetPrune.

## [Unreleased]

## [0.1.0] - Planned

### Added

- .NET 10 stream API for physical projection of flat Parquet columns.
- Pre-write checks of schema annotations, integer bounds and counts, codec and row-group sizes, and page counts against chunk ranges for every column.
- Byte-for-byte copying of selected compressed chunks and projection of files with a verified redundant Arrow schema.
