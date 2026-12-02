# Parquet fixtures

The small synthetic fixtures cover empty files, dropped decimal and timestamp leaves, a two-column sample, and pre-write refusal cases. The compatibility checks generate additional valid files with PyArrow 26.0.1. The filter suite generates two-group writer files and projects each column separately, with page counts present and omitted. PyArrow equality filters must return the same ordered rows as filtering the decoded groups. SNAPPY V1 and V2 text controls keep all four matching rows with exact or shortened bounds, including when a sibling ID is retained. Synthetic footer tests cover each bound separately, malformed and valid logical values, and header-size boundaries with opaque bodies. Files contain generated test values.

The standard suite uses the six files in `tests/Compatibility` to generate full inputs with their original values and row groups plus an interleaved column to discard. PyArrow and Parquet.Net compare the projected schemas, groups and values. SHA-256 comparisons use the retained compressed chunks in each generated source.

The same suite pairs valid writer files with a truncated footer, unknown annotation and codec, and invalid or unsupported Arrow schema declarations. It checks the public error and diagnostic and observes the destination for both column selections.
