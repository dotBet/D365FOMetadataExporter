# D365FO metadata exporter

A Windows x64 **.NET Framework 4.7.2** library and CLI for exporting available,
raw D365FO design-time metadata from a `PackagesLocalDirectory` tree into Parquet.
No D365FO assemblies, running AOS, database, or network connection are required.

All non-excluded input files are retained byte-for-byte, including unknown AOT
types, extensions, X++ source embedded in XML, labels, and metadata resources.
Common types also have configurable analytical tables. Extensions remain separate;
this is **not** an effective-metadata resolver.

**Coverage is validated with synthetic fixtures, not a real D365FO installation.**
The supplied profile is a starting point: configure discovery and projections for
your environment. A successful export means complete for discovered files, not
proof that every installed AOT object or source file is available. Binary-only
packages cannot supply missing source.

## Architecture

```mermaid
flowchart LR
    CLI["CLI (.NET Framework 4.7.2)"] --> Library[Reusable exporter library]
    App[Other .NET application] --> Library
    Source[PackagesLocalDirectory] -->|Read only| Discovery[Configurable discovery]
    Library --> Discovery
    Discovery --> Raw[Original bytes and provenance]
    Raw --> Generic[Lossless Parquet datasets]
    Raw --> XML[XML node extraction]
    XML --> Typed[Configurable typed Parquet datasets]
    Discovery --> Diagnostics[Coverage and diagnostics]
    XML --> Diagnostics
    Generic --> Stage[Staged publication]
    Typed --> Stage
    Diagnostics --> Stage
    Stage --> Output[Export directory and manifest]
```

## Build and run

Install a current .NET SDK, the .NET Framework 4.7.2 developer/targeting pack, and
an x64 Windows .NET Framework runtime (4.7.2 or a compatible later 4.x release).
ParquetSharp includes native x64 dependencies; deploy the **whole build output**,
not just the executable. Its native library may require the Microsoft Visual C++
2015-2022 x64 redistributable on the target VM.

```powershell
dotnet build D365FOMetadataExporter.sln -c Release
dotnet test tests\D365FOMetadataExporter.Tests\D365FOMetadataExporter.Tests.csproj -c Release
dotnet run --project benchmarks\D365FOMetadataExporter.Benchmarks\D365FOMetadataExporter.Benchmarks.csproj -c Release -- --filter "*ExportBenchmarks*" --job Dry

& .\src\D365FOMetadataExporter.Cli\bin\Release\net472\D365FOMetadataExporter.Cli.exe `
  --input 'K:\AOSService\PackagesLocalDirectory' `
  --output 'C:\Exports\Metadata' `
  --config '.\config\default.xml'
```

The benchmark project measures end-to-end export time and managed allocations for
many small XML files, one large XML file, and raw binary resources. The `Dry` job
above is a smoke check; omit `--job Dry` for BenchmarkDotNet's normal measurement
run. Setup and output cleanup are excluded from measured iterations. Results are
written under `BenchmarkDotNet.Artifacts\`; synthetic workloads are comparative
signals, not a substitute for benchmarking an authorized package-tree snapshot.

Omit `--config` to use the embedded default profile. `--help` lists the options.
Input and output must not overlap. Root paths and reparse-point ancestors are
rejected; reparse points within the input are reported and not followed.
Use a quiescent or copied package tree: files are locked against writes while
read, but the entire input tree is not a transactional snapshot.

Exit codes:

| Code | Meaning |
| --- | --- |
| 0 | All discovered, non-excluded files exported without reported warnings |
| 2 | Export published with coverage/projection warnings; inspect diagnostics |
| 1 | Failed export or invalid arguments/configuration |

Existing output fails unless `--replace` is supplied. Replacement requires an
exporter manifest. Writes finish in a sibling staging directory before publication;
the previous export is moved to a uniquely named backup and retained for recovery.
If publication fails, restoration is attempted. Staging and backup paths are local
to the output parent; directory renames are not a cross-process transaction.
Failed staging output is incomplete and is never advertised as a valid export.
The CLI prints the staging path; remove failed staging directories or old backups
manually only after inspecting them. Exports should not run concurrently against
the same output path.

### Download a GitHub build

After pushing the workflow to the default branch, open **Actions > Build
downloadable ZIP > Run workflow** and select the branch to build.
The Windows runner builds the solution in Release mode and uploads
`D365FOMetadataExporter-win-x64` under the completed run's **Artifacts**.
Download the artifact, extract the contained ZIP, and keep the entire application
directory together. It includes the CLI, library, dependencies, configuration,
documentation and project license.

This is a manually requested build artifact, retained for 14 days, not a GitHub
release or pre-release. It does not run tests or validate real D365FO metadata.
The .NET Framework and native-runtime prerequisites above still apply.

## Library

Reference `src\D365FOMetadataExporter\D365FOMetadataExporter.csproj` from an x64
.NET Framework 4.7.2 application:

```csharp
var result = new D365FOMetadataExporter.MetadataExporter().Export(
    new D365FOMetadataExporter.ExportOptions
    {
        InputDirectory = @"K:\AOSService\PackagesLocalDirectory",
        OutputDirectory = @"C:\Exports\Metadata",
        Configuration = D365FOMetadataExporter.ExportConfiguration.Load(@"config\default.xml"),
        Replace = false
    },
    Console.WriteLine);
```

The synchronous API returns artifact/warning counts, an exit-code equivalent, and
the previous export's backup path when replaced. Fatal input, configuration, or
write errors throw; callers must surface them. Progress callbacks run synchronously.

## Configuration

`config\default.xml` is both the editable example and the embedded default. A custom
file **replaces**, rather than merges with, the default. XML DTDs are prohibited.
The configuration is recorded inside the manifest for reproducibility.

Use [`config\data-model.xml`](config/data-model.xml) to export model descriptors,
tables and extensions, views, data entities, EDTs, and enums with their fields,
relations, indexes, and data sources. It excludes other artifact paths, including
classes, forms, security objects, labels, and resources, and defines no source-code
datasets. Included XML files are still preserved byte-for-byte and expanded into
`xml_nodes`; if an included table/view/entity file embeds X++ methods or source,
that content remains in the raw artifact and XML nodes. This profile therefore
excludes code-oriented artifacts, but cannot guarantee source-free output.

- `exclude pattern="..."`: case-insensitive regular expressions over the complete
  source-relative path, normalized to `/`. The default excludes `bin`, `obj`,
  `XppMetadata`, and compiled file extensions. Excluded files are counted, not
  exported. Retain appropriate binary exclusions in custom profiles.
- `discover pattern="..."`: first matching regex wins. Named groups `package`,
  `model`, and `type` must yield nonempty values. The default recognizes
  `Package/Descriptor/Model.xml`, `Package/Model/AxType/...`, and
  `Package/Model/LabelResources|Resources/...`. **Unmatched files are always
  preserved** and reported as unclassified, not silently dropped.
- `expect type="AxTable"`: optional expected artifact type. Absence generates a
  warning. This checks presence only, not whether all objects of that type exist.
- `dataset name="..." type="..." select="..."`: artifact-type regex and an
  XPath 1.0 selector for rows. Dataset names must be safe unique identifiers.
- `column name="..." select="..." type="string|long|bool"`: relative XPath for a
  scalar column. A node-set must have at most one result. Multiple results fail
  explicitly; use a child dataset for repeated values. Missing selections produce
  null, not inferred D365FO defaults. Strings are the default column type.

Use `local-name()` XPath selectors for namespace-independent matching, as the
default profile does. No XML namespace bindings are assumed. Namespace distinctions
remain intact in raw bytes and expanded XML node names.

```xml
<export version="1" profile="my-environment">
  <exclude pattern="(^|/)bin(/|$)|\.(dll|exe|pdb)$" />
  <discover pattern="^(?&lt;package&gt;[^/]+)/(?&lt;model&gt;[^/]+)/(?&lt;type&gt;Ax[^/]+)/.+$" />
  <expect type="AxTable" />
  <dataset name="table_summary" type="^AxTable$" select="/*">
    <column name="name" select="*[local-name()='Name']" />
    <column name="per_company" select="*[local-name()='SaveDataPerCompany']" type="bool" />
  </dataset>
</export>
```

Boolean conversion accepts `Yes/No`, `True/False`, and `1/0` (case-insensitive).
Integer conversion uses invariant signed 64-bit parsing. Invalid values produce a
null typed cell and a warning. Every non-string column has a companion `_raw`
string column to retain its lexical value. Unknown XML properties remain in the
raw artifact and generic XML nodes regardless of selective typed projections.

## Output schemas (version 1)

Open the [Parquet data-structure visualization](docs/parquet-data-structure.html)
in a browser for the record relationships and all 22 default file schemas,
including shared identity columns and generated `_raw` columns. The self-contained
page works offline and provides file/column filtering.

Files are created lazily: absent datasets have no file. The manifest catalogs every
created dataset's columns, CLR types, and row count. Parquet uses Snappy compression.
Physical row order is not a contract; use IDs, node paths and ordinals.

| Dataset | Columns / interpretation |
| --- | --- |
| `artifacts` | `artifact_id`, `package`, `model`, `artifact_type`, `name` (file stem), `source_path`, `byte_length`, `chunk_count`, `sha256` |
| `artifact_chunks` | `artifact_id`, zero-based `chunk_index`, binary `content` (up to 64 KiB per chunk) |
| `xml_nodes` | `artifact_id`, `node_id`, `parent_id`, `node_path`, zero-based `ordinal`, `expanded_name`, `leaf_value` |
| Configured typed datasets | `artifact_id`, `node_id`, `parent_id`, `node_path`, `ordinal`, followed by configured columns and generated `_raw` columns |

Artifact IDs are SHA-256 of UTF-8 normalized source-relative paths (case preserved);
node IDs hash the artifact ID plus a positional XML element path such as `/0/2/1`.
Root nodes have the artifact ID as parent; other parents resolve through
`xml_nodes`, including collection-container nodes with no typed row. IDs do not
merge duplicate object names, models, packages, layers, or extensions. Inserting
XML siblings can change node IDs. Model-layer information, when present, is
projected from descriptors into `models`; it is not guessed for other artifacts.

Reconstruct each file by selecting its chunks, sorting by `chunk_index`, and
concatenating `content`; verify byte length and SHA-256 against `artifacts`.
Empty files have zero chunks. Raw bytes, not `xml_nodes` or analytical projections,
are the authoritative lossless representation (including attributes, comments,
namespaces, whitespace, encodings, and CDATA).

Default typed datasets:

| Area | Datasets |
| --- | --- |
| Models | `models` |
| Tables and child definitions | `tables`, `fields`, `relations`, `relation_constraints`, `indexes`, `index_fields` |
| Views and data entities | `views`, `data_entities`, shared `fields`, `relations`, `data_sources` |
| X++ | `classes`, `methods` |
| Forms | `forms`, `form_controls`, `data_sources`, `methods` |
| Types | `edts`, `enums`, `enum_values` |
| Security | `security`, `security_references` |

These are selective analytical projections, **not an exhaustive semantic schema**
for every variant. Extend mappings for your environment. Labels and resources are
retained raw; label text is not resolved into display strings in other tables.
Unmapped AOT XML types generate warnings. XML node extraction is limited to 16 Mi
characters per file; oversized, malformed or DTD-bearing XML remains available raw
and is reported as unprojected. Raw binary/text content is chunked without that
file-size limit. Row groups flush at 512 rows or approximately 4 MiB of buffered
cell data (whichever comes first); a single large XML value can exceed the byte
target. Projection memory is bounded by the per-file XML limit, rather than total
package-tree size; native writer metadata still grows with row groups and datasets.

`diagnostics.xml` identifies unclassified files, unsupported projections, parse and
conversion errors, reparse points, missing configured types, empty inputs, and
packages with no classified design-time content. Missing-source detection is
heuristic: a package with some sources can still be incomplete. `manifest.xml`
records the profile, configuration, dataset catalog, counts and coverage caveat.

## Validation and handling exported data

For an end-to-end real-environment procedure, follow the
[real D365FO validation guide](docs/real-d365fo-validation.md). It covers safe
snapshot capture, independent inventories and chunk checksums, configuration
coverage, XML/AOT comparisons, diagnostics, repeatability and sign-off.

Tests use synthetic multi-package/model XML, extensions, source, labels/resources,
unknown content, partial input, configurable mappings, CLI exit codes, and failed
replacement. An independent Parquet.Net reader checks bytes, values and row groups
written by ParquetSharp. Validate your profile against an authorized development
VM before relying on real-world AOT coverage.

Exported files may contain proprietary source code and embedded secrets. Keep
exports out of source control and restrict access appropriately; nothing is uploaded
by the exporter.

## License

This project is licensed under the [Apache License 2.0](LICENSE).
Exported D365FO metadata and third-party dependencies remain subject to their own
licenses and applicable distribution requirements.
