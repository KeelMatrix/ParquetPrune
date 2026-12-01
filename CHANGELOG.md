# Changelog

This file records user-visible changes to ParquetPrune.

## [Unreleased]

## [0.1.0] - Planned

### Added

- .NET 10 stream API for physical projection of flat Parquet columns.
- Pre-write checks of schema annotations, comparable legacy and modern bounds, value counts and codec and row-group sizes for every column. Stored and uncompressed sizes must fit the page headers implied by the footer.
- Byte-for-byte copying of selected compressed chunks and projection of files with a verified redundant Arrow schema.
