# Parquet fixtures

The small synthetic fixtures cover empty files, dropped decimal and timestamp leaves, a two-column sample, and pre-write refusal cases. The compatibility checks generate additional valid files with PyArrow 26.0.1. The filter suite generates two-group writer files and projects each column separately, with page counts present and omitted. PyArrow equality filters must return the same ordered rows as filtering the decoded groups. Synthetic footer tests check the header-size boundaries with opaque bodies. Files contain generated test values.
