# Security Policy

## Reporting a Vulnerability

Email keelmatrix@gmail.com privately. Keep vulnerability details out of public issues and pull requests. Include the package version, .NET runtime, expected and observed behavior, and impact. If possible, include a minimal reproduction using synthetic data. Remove private records, credentials and identifying paths.

## Supported Versions

The latest released line has priority for security fixes.

## Handling input

Before writing, the library checks the encoding and logical limits of every statistics bound, compares bounds where their order is defined, and verifies that declared sizes and regions can hold the required page headers. For each group, the library checks whether the declared width and usable bounds permit the required distinct values. For FLOAT and DOUBLE, the count must fit the native values in the combined range, possible NaNs and non-null rows. An omitted NaN count leaves NaNs possible. A loose bound may exceed the width when the values can still fit. The library also checks counts, sizes and offsets of page-free columns. All checks apply to discarded fields.

The library copies retained pages without decoding them. A consistent footer can still misdescribe the values in those pages. Downstream readers still process the retained page bytes. Use independently trusted storage, exclusive stream positions and host resource controls when accepting untrusted input. Removing a column from a new file leaves the source, backups and repeated values in other columns under the caller's control. [File profile](docs/file-profile.md)
