# Changelog

This file records user-visible changes to ParquetPrune.

## [Unreleased]

## [0.1.0] - 2026-12-13

### Added

- The [.NET 10 stream API](README.md#quick-start) lets you select columns by name from a [flat Parquet file](docs/file-profile.md) and write them to a standalone Parquet file.
- ParquetPrune copies the selected compressed chunks byte for byte and preserves the original column order and row groups, including empty groups.
- Before writing any output, ParquetPrune checks column widths, statistics and chunk ranges in the footer for every column, including those you discard.
