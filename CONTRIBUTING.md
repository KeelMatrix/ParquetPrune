# Contributing

Install the .NET SDK selected by `global.json` and Python 3.13 with `pyarrow==26.0.1`. Run commands from the repository root.

```sh
dotnet run --project tests/Projection.Tests -c Release
python tests/interop.py standard
python tests/interop.py limits
python tests/interop.py large
python build/validate.py
```

The large-file check needs approximately 2.2 GB of free temporary storage. Local validation writes package archives under `artifacts/` and installs the package in a temporary clean consumer. When developing without the package icon, use `python build/validate.py --local-iconless` for an explicitly iconless development archive.

Review public API changes against the unshipped API baseline, the supported file profile, examples and changelog. Check both readers and compressed chunk hashes when changing metadata handling. Report security issues privately. [Security policy](SECURITY.md) · [Code of conduct](CODE_OF_CONDUCT.md)
