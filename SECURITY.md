# Security policy

Report vulnerabilities privately to keelmatrix@gmail.com. Include the affected version, .NET runtime and the impact. Use synthetic data for reports. The latest released line has priority for security fixes.

The library validates metadata, budgets and declared regions before writing. It copies compressed pages without interpreting their contents. Downstream readers still process the retained page bytes. Use independently trusted storage, exclusive stream positions and host resource controls when accepting untrusted input. Removing a column from a new file leaves the source, backups and repeated values in other columns under the caller's control. [File profile](docs/file-profile.md)
