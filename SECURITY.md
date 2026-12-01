# Security policy

## Reporting a Vulnerability

Email keelmatrix@gmail.com privately. Keep vulnerability details out of public issues and pull requests. Include the package version, .NET runtime, expected and observed behavior, and impact. If possible, include a minimal reproduction using synthetic data. Remove private records, credentials and identifying paths.

## Supported Versions

The latest released line has priority for security fixes.

## Handling input

The library validates metadata, budgets and declared regions before writing. It copies compressed pages without interpreting their contents. Downstream readers still process the retained page bytes. Use independently trusted storage, exclusive stream positions and host resource controls when accepting untrusted input. Removing a column from a new file leaves the source, backups and repeated values in other columns under the caller's control. [File profile](docs/file-profile.md)
