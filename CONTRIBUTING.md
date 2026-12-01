# Contributing

Install the .NET SDK selected by `global.json` and Python 3.13 with `pyarrow==26.0.1`. Run commands from the repository root.

```sh
dotnet run --project tests/Projection.Tests -c Release
python tests/interop.py standard
python tests/interop.py filters
python tests/interop.py limits
python tests/interop.py large
python build/validate.py
```

The large-file check needs approximately 2.2 GB of free temporary storage. Local validation writes package archives under `artifacts/` and installs the package in a temporary clean consumer. When developing without the package icon, use `python build/validate.py --local-iconless` for an explicitly iconless development archive.

Platform qualification runs the Release tests and a clean package consumer on Debian 13 x64, Windows 11 x64 and macOS 15 arm64. Record the OS edition, architecture, SDK, commit and package hash for each run. The Windows Server 2025 workflow job provides additional coverage. Windows 11 x64 requires a separate run on that edition.

The 0.1.0 public API is in `PublicAPI.Shipped.txt`. Record subsequent public additions in `PublicAPI.Unshipped.txt` and promote the intended declarations when preparing a release. Dependency versions for the solution live in `Directory.Packages.props`. The isolated consumer pins the product version it installs.

For a profile change, update the file profile, affected examples, compatibility fixtures and changelog. Compare decoded values with both readers, compare equality filters with filtering fully decoded groups, and check retained compressed bytes. [File profile](docs/file-profile.md)

Report ordinary bugs in the issue tracker. Send vulnerability details privately using the security policy. The conduct policy explains how to report behavior in project spaces. [Security policy](SECURITY.md#reporting-a-vulnerability) · [Code of conduct](CODE_OF_CONDUCT.md#enforcement)
