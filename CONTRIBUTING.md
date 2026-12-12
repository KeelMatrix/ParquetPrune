# Contributing

Install the .NET SDK selected by `global.json` and Python 3.13 with `pyarrow==26.0.1`. Run commands from the repository root.

```sh
dotnet run --project tests/Projection.Tests -c Release
python tests/interop.py standard
python tests/interop.py layouts
python tests/interop.py widths
python tests/interop.py filters
python tests/interop.py limits
python tests/interop.py large
python build/validate.py
```

The large-file check needs approximately 2.2 GB of free temporary storage. Local validation writes package archives under `artifacts/` and installs the package in a temporary clean consumer. When developing without the package icon, use `python build/validate.py --local-iconless` for an explicitly iconless development archive.

The [CI workflow](.github/workflows/ci.yml) runs `python build/validate.py` on pushes and pull requests to `main`, including documentation changes. Manual runs use the same standard package. Each [supported platform](README.md#platform-support) builds and tests in Release, checks the package and symbols, and installs the package in a clean consumer. The **Package validation** check requires all three jobs to succeed.

Record the OS edition, architecture, SDK, commit and package hash for each run.

The 0.1.0 public API is in `PublicAPI.Shipped.txt`. Record subsequent public additions in `PublicAPI.Unshipped.txt` and promote the intended declarations when preparing a release. Dependency versions for the solution live in `Directory.Packages.props`. The isolated consumer pins the product version it installs.

For a profile change, update the file profile, affected examples, compatibility fixtures and changelog. Compare decoded values with both readers, compare equality filters with filtering fully decoded groups, and check retained compressed bytes. The layouts suite exercises optional bit lengths and empty groups. The footer tests enumerate possible values in small floating-point ranges and check extreme counts separately. The widths suite pairs legal and contradictory declarations and checks every selection, including projections that drop the affected field. [File profile](docs/file-profile.md) · [Reader limits and test data](tests/Fixtures/README.md)

Report ordinary bugs in the issue tracker. Send vulnerability details privately using the security policy. The conduct policy explains how to report behavior in project spaces. [Security policy](SECURITY.md#reporting-a-vulnerability) · [Code of conduct](CODE_OF_CONDUCT.md#enforcement)

## Preparing the first release

Keep the unreleased badge, notice and coming-soon installation heading in the root README through release-candidate review. After the candidate is accepted, remove the badge and notice, restore `## Install`, and finalize the dated `CHANGELOG.md` entry in the same pre-tag commit. Check the installation command and affected links in the root and package READMEs.

Run `python build/validate.py --release-tag v0.1.0` before tagging. It checks the version, release notes, root README and README in the standard NuGet archive. Push the finalization commit for independent verification and green CI. Obtain release authorization for that exact commit before tagging it. The tag workflow repeats validation before publishing the checked archive.

If first publication is postponed, abandoned or fails, check the package feed. Restore the root markers on the default branch if the package remains unpublished and the release attempt has stopped. If the package is published but installation fails, document the installation problem.
