# Third-party notices

The internal Parquet footer model and Compact Protocol codec in `src/KeelMatrix.ParquetPrune/Format` derive from EngineeredWood 0.4.0, copyright clast-project, under Apache License 2.0. KeelMatrix adapted the decoder, encoder and models for strict bounded metadata admission and compressed chunk projection. The original extraction manifest is in `licenses/EngineeredWood/vendored-source-manifest.json`. The complete list of 23 source paths and Git blob identities is in `licenses/EngineeredWood/sources.tsv`. Review upstream diffs against this pin and rerun the reader comparisons before updating. [EngineeredWood source](https://github.com/clast-project/engineered-wood/tree/8b0fe5ea246cc6cede41c6a87730b343b9777f55)

The package includes the original Apache license in `licenses/EngineeredWood/LICENSE`. KeelMatrix-authored code uses the MIT license in `LICENSE`. Apache.Arrow and Apache.Arrow.Scalars 23.0.0 are separate Apache-2.0 dependencies.
