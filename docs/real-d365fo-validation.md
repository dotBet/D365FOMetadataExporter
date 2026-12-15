# Validating against a real D365FO environment

This runbook validates **available raw design-time metadata**, not business data,
compiled assemblies, or the effective AOT after extension merging.

Use an authorized development/build environment or an approved offline copy of
its metadata. Do not start with a production runtime. A runtime deployment can
contain binaries without the source needed for this export.

The exporter currently has synthetic-test coverage only. Completing this runbook
produces evidence for **your particular application/platform version, package
snapshot and configuration**; it does not certify every D365FO version.

## 1. Define what passing means

Validate these separately:

| Layer | Required evidence |
| --- | --- |
| Input scope | An independently agreed list of packages/models, metadata categories and exclusions |
| Raw completeness | Every non-excluded file in the frozen input has exactly one artifact record |
| Raw integrity | Source bytes, inventory hash, artifact hash and reconstructed chunk hash agree |
| Classification | Package, model and artifact type are correct; unclassified files are reviewed |
| Typed projection | Configured row counts and values match the raw XML, not just another exported table |
| D365FO semantics | A developer confirms representative objects and extension boundaries against AOT |
| Operational behavior | Repeatable output, documented warnings, acceptable resources and safe replacement |

Exit code `0` alone is **not** sufficient. A wrong XPath can select zero rows, or
a missing XML property can become null, without producing a warning.

Do not use the SQL database, OData `$metadata`, data entities alone, or record counts
as an inventory of all AOT metadata. They describe different scopes.

## 2. Prepare the machine and evidence folder

### Build machine

From the repository root:

```powershell
dotnet build D365FOMetadataExporter.sln -c Release
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
dotnet test tests\D365FOMetadataExporter.Tests\D365FOMetadataExporter.Tests.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw 'Synthetic tests failed.' }
```

### D365FO validation machine

Requirements:

- Windows x64, .NET Framework 4.7.2 or a compatible later 4.x runtime.
- The entire CLI Release output, including managed dependencies,
  `ParquetSharpNative.dll` and the executable configuration.
- Any required Microsoft Visual C++ x64 redistributable.
- Read access to the metadata snapshot and write access to a separate validation
  directory. Administrator privileges should not be necessary for the exporter.
- An approved independent Parquet reader. The examples below use the
  [DuckDB Windows CLI](https://duckdb.org/docs/stable/clients/cli/overview).
  Local Parquet reads require no cloud service or remote upload.

The SDK/targeting pack is needed to build, not just to run a copied CLI.
Do not copy exporter dependencies into the D365FO `bin` directory or change AOS
assembly bindings.

Use new directories for each case. The examples assume the following paths;
change them together to suit your machine:

```powershell
$ErrorActionPreference = 'Stop'
$Case = 'C:\D365Validation\case01'
$InputRoot = Join-Path $Case 'Input'
$OutputRoot = Join-Path $Case 'Export'
$Evidence = Join-Path $Case 'Evidence'
$Profile = Join-Path $Case 'validation.xml'
$Cli = 'C:\Tools\D365FOMetadataExporter\D365FOMetadataExporter.Cli.exe'

New-Item -ItemType Directory -Path $Evidence -Force | Out-Null
& $Cli --help
if ($LASTEXITCODE -ne 0) { throw 'CLI startup failed.' }
```

Do not create `Export` in advance. Keep input, output, evidence and configuration
outside one another where appropriate; in particular, output must not contain or
be contained by input.

Record in the evidence folder:

- D365FO application/platform versions and snapshot identity.
- Exporter commit/build identity; hashes of the deployed binaries.
- Runtime/OS information, profile and its SHA-256, independent-reader version.
- The intended packages/models and any known binary-only dependencies.
- Validator/reviewer, acceptance criteria, results and unresolved exceptions.

Treat all evidence as sensitive: even filenames and diagnostics can identify
proprietary customizations. Keep exports/evidence out of Git and public tools.

## 3. Identify and freeze the correct source

1. In the D365FO development tools, identify the actual configured metadata
   directories. `K:\AOSService\PackagesLocalDirectory` and
   `C:\AOSService\PackagesLocalDirectory` are examples, not guarantees.
2. Select a package you own and understand for the first run. Include a standard
   package and additional ISV/custom packages in later runs where authorized.
3. Use an approved copy/snapshot procedure while builds, package installation,
   source synchronization and metadata edits are quiescent. No AOS shutdown,
   database synchronization or D365FO rebuild is required by this exporter.
   Coordinate any environment changes separately with its owner.
4. Preserve directory topology. The input must be the directory **containing
   package folders**, not a model or package folder itself:

   ```text
   C:\D365Validation\case01\Input\
     MyPackage\
       Descriptor\
         MyModel.xml
       MyModel\
         AxTable\
           MyTable.xml
         AxClass\
           MyClass.xml
   ```

5. Preserve descriptor files, labels, resources, encoding and original bytes.
   Do not flatten folders, re-save XML, or strip unfamiliar metadata.
6. Avoid junctions/symbolic links. The exporter rejects reparse-point ancestors
   and reports/skips reparse points inside the input.
7. Leave the snapshot unchanged through inventory, export and verification.

A copied package can be exported on a separate machine; installed D365FO assemblies
are not required. However, an incomplete source-control checkout is not proof of
the complete installed AOT. Reconcile package/model scope with the environment owner.

Microsoft background:
[models and packages](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-tools/models)
and [third-party runtime packages](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-tools/manage-runtime-packages).

## 4. Prepare an environment-specific profile

Copy [the full default profile](../config/default.xml) to `validation.xml`.
Edit the copy, not the frozen input.

- Set a recognizable `profile` attribute.
- Check discovery against actual relative paths. Matching uses `/` internally,
  even on Windows, and requires nonempty named `package`, `model` and `type` groups.
- Review every exclusion. The default omits `bin`, `obj`, `XppMetadata` and several
  compiled file extensions. Obtain explicit agreement that these exclusions fit
  the intended **design-time** scope.
- Keep all required default datasets when adding your mappings: a custom file
  replaces the entire embedded profile.
- Add `<expect type="AxTable" />`, for example, only when that type is known to be
  present in this particular snapshot. Expectations check type presence, not counts.
- Inspect real XML when authoring XPath. Use `local-name()` for namespace-tolerant
  selectors; do not assume every version or extension uses the same structure.

For any category required by the agreed scope but missing from the source,
record that as unavailable. Do not simply remove an expectation or add an exclusion
to obtain a green run.

## 5. Create an independent input inventory

Run this in the same PowerShell session after setting the variables above.
It reads the snapshot, applies only the configured exclusions, and hashes every
included file. It deliberately does not use exporter discovery to decide which
files should exist. An unclassified file is still required in the export.

This baseline rejects reparse points rather than silently traversing them. If
your scope intentionally contains them, resolve their treatment explicitly and
capture the resulting scope limitation before proceeding.

```powershell
$InputRoot = (Resolve-Path -LiteralPath $InputRoot).ProviderPath.TrimEnd('\')
[xml]$Config = Get-Content -LiteralPath $Profile -Raw
$RegexOptions = [System.Text.RegularExpressions.RegexOptions]::IgnoreCase -bor
    [System.Text.RegularExpressions.RegexOptions]::CultureInvariant
$Exclusions = @($Config.export.exclude | ForEach-Object {
    [regex]::new($_.pattern, $RegexOptions, [TimeSpan]::FromSeconds(2))
})

function Get-SnapshotFiles {
    param([string]$Root)
    $Pending = [System.Collections.Generic.Stack[string]]::new()
    $Pending.Push($Root)
    while ($Pending.Count -gt 0) {
        $Directory = $Pending.Pop()
        foreach ($Entry in Get-ChildItem -LiteralPath $Directory -Force) {
            if (($Entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Resolve reparse point before validation: $($Entry.FullName)"
            }
            if ($Entry.PSIsContainer) { $Pending.Push($Entry.FullName) }
            else { $Entry }
        }
    }
}

function Write-InputInventory {
    param([string]$CsvPath)
    Get-SnapshotFiles -Root $InputRoot | ForEach-Object {
        $Relative = $_.FullName.Substring($InputRoot.Length + 1).Replace('\', '/')
        $Excluded = $false
        foreach ($Rule in $Exclusions) {
            if ($Rule.IsMatch($Relative)) { $Excluded = $true; break }
        }
        $Hash = ''
        if (-not $Excluded) {
            $Hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
        [pscustomobject]@{
            source_path = $Relative
            byte_length = $_.Length
            excluded = $Excluded
            sha256 = $Hash
        }
    } | Export-Csv -LiteralPath $CsvPath -NoTypeInformation -Encoding UTF8
}

Write-InputInventory -CsvPath (Join-Path $Evidence 'input-before.csv')
Get-FileHash -LiteralPath $Profile -Algorithm SHA256 |
    Format-List | Out-File (Join-Path $Evidence 'profile-hash.txt')
```

Review the CSV's excluded paths with the package owner. Inventory/export agreement
cannot detect an incorrectly agreed exclusion policy by itself.

## 6. Run the first export and preserve its result

Keep logs outside the input and output:

```powershell
& $Cli --input $InputRoot --output $OutputRoot --config $Profile `
    1> (Join-Path $Evidence 'export.stdout.log') `
    2> (Join-Path $Evidence 'export.stderr.log')
$ExportExitCode = $LASTEXITCODE
$ExportExitCode | Set-Content (Join-Path $Evidence 'exit-code.txt')

if ($ExportExitCode -notin @(0, 2)) {
    throw "Export failed with exit code $ExportExitCode. Inspect stderr and the staging path."
}

[xml]$Manifest = Get-Content -LiteralPath (Join-Path $OutputRoot 'manifest.xml') -Raw
[xml]$Diagnostics = Get-Content -LiteralPath (Join-Path $OutputRoot 'diagnostics.xml') -Raw
$Manifest.'metadata-export' | Select-Object status, artifacts, warnings, 'excluded-files'
@($Diagnostics.diagnostics.warning) |
    Where-Object { $null -ne $_ } |
    Group-Object code | Select-Object Name, Count

Write-InputInventory -CsvPath (Join-Path $Evidence 'input-after.csv')
$Drift = @(Compare-Object `
    (Import-Csv (Join-Path $Evidence 'input-before.csv')) `
    (Import-Csv (Join-Path $Evidence 'input-after.csv')) `
    -Property source_path, byte_length, excluded, sha256)
if ($Drift.Count -ne 0) { throw 'Input changed during validation; discard the comparison and recapture.' }
```

Also retain the complete profile: the manifest embeds it, but a separate copy is
convenient evidence. For an empty input or missing dataset, stop and investigate;
do not fabricate empty Parquet files to make downstream checks pass.

### Diagnostic disposition

| Code | What to investigate |
| --- | --- |
| `unclassified` | Wrong input root or a missing discovery rule; raw content is retained |
| `no-typed-mapping` | AOT XML type has generic preservation but no configured analytical mapping |
| `xml-not-projected` | Malformed XML, DTD, or the fixed 16 Mi-character limit; inspect the specific message |
| `invalid-typed-value` | Real lexical value does not fit configured `long`/`bool`; raw companion is retained |
| `source-unavailable` | No classified non-descriptor content in a package; could be binary-only, incomplete or misclassified |
| `expected-type-missing` | Profile expectation absent; distinguish legitimately absent from missing source |
| `reparse-point` | File/directory was not followed or exported |
| `empty-input` | Wrong directory, no metadata, or overly broad exclusions |

Exit `2` can be acceptable for an explicitly limited **raw** export, but only with
a reviewed exception list. It does not automatically pass typed-table acceptance.

## 7. Reconcile file inventory and Parquet with an independent reader

Start the approved DuckDB executable:

```powershell
& 'C:\Tools\DuckDB\duckdb.exe'
```

The following blocks are SQL, entered in that session. Adjust the absolute
Windows paths if you changed the case directory. No files are uploaded.

```sql
CREATE VIEW artifacts AS
SELECT * FROM read_parquet('C:\D365Validation\case01\Export\artifacts.parquet');
CREATE VIEW chunks AS
SELECT * FROM read_parquet('C:\D365Validation\case01\Export\artifact_chunks.parquet');
CREATE VIEW source_inventory AS
SELECT source_path, CAST(byte_length AS BIGINT) AS byte_length,
       CAST(excluded AS BOOLEAN) AS excluded, sha256
FROM read_csv('C:\D365Validation\case01\Evidence\input-before.csv', all_varchar = true);

SELECT count(*) AS exported_files FROM artifacts;
SELECT excluded, count(*) AS files FROM source_inventory GROUP BY excluded;
SELECT package, model, artifact_type, count(*) AS files
FROM artifacts GROUP BY package, model, artifact_type
ORDER BY package, model, artifact_type;
```

Compare the counts to `artifacts` and `excluded-files` in the manifest. Each query
below must return **zero rows**:

```sql
-- No duplicate artifact IDs or source paths.
SELECT artifact_id FROM artifacts GROUP BY artifact_id HAVING count(*) <> 1;
SELECT source_path FROM artifacts GROUP BY source_path HAVING count(*) <> 1;

-- No missing, unexpected, excluded, resized or hash-mismatched artifacts.
SELECT s.source_path AS source_file, a.source_path AS exported_file
FROM (SELECT * FROM source_inventory WHERE NOT excluded) s
FULL OUTER JOIN artifacts a ON a.source_path = s.source_path
WHERE s.source_path IS NULL OR a.source_path IS NULL
   OR s.byte_length IS DISTINCT FROM a.byte_length
   OR s.sha256 IS DISTINCT FROM a.sha256;

-- No orphan chunks or duplicate chunk indexes.
SELECT c.artifact_id FROM chunks c
LEFT JOIN artifacts a USING (artifact_id) WHERE a.artifact_id IS NULL;
SELECT artifact_id, chunk_index FROM chunks
GROUP BY artifact_id, chunk_index HAVING count(*) <> 1;

-- No invalid chunk lengths/indexes.
SELECT artifact_id, chunk_index FROM chunks
WHERE content IS NULL OR chunk_index IS NULL OR chunk_index < 0
   OR octet_length(content) NOT BETWEEN 1 AND 65536;

-- Chunk counts, sequence endpoints and total byte counts must agree.
WITH actual AS (
    SELECT artifact_id, count(*) AS n, sum(octet_length(content)) AS bytes,
           min(chunk_index) AS first_index, max(chunk_index) AS last_index
    FROM chunks GROUP BY artifact_id
)
SELECT a.source_path
FROM artifacts a LEFT JOIN actual c USING (artifact_id)
WHERE a.chunk_count <> coalesce(c.n, 0)
   OR a.byte_length <> coalesce(c.bytes, 0)
   OR (a.chunk_count > 0 AND
       (c.first_index <> 0 OR c.last_index <> a.chunk_count - 1));
```

Together, uniqueness, count and endpoint checks establish consecutive chunk
indexes. Zero-byte files must have zero chunks.

### Reconstruct bytes and verify chunk hashes

Metadata-hash agreement alone does **not** prove that chunk content is intact.
This additional query reassembles bytes in order and hashes them independently.
Start with one known package by replacing `MyPackage`:

```sql
WITH selected AS (
    SELECT * FROM artifacts WHERE package = 'MyPackage'
), reconstructed AS (
    SELECT a.artifact_id,
           sha256(unhex(coalesce(
               string_agg(hex(c.content), '' ORDER BY c.chunk_index)
                   FILTER (WHERE c.chunk_index IS NOT NULL), ''
           ))) AS reconstructed_sha256
    FROM selected a LEFT JOIN chunks c USING (artifact_id)
    GROUP BY a.artifact_id
)
SELECT a.source_path, a.sha256, r.reconstructed_sha256
FROM selected a JOIN reconstructed r USING (artifact_id)
WHERE a.sha256 IS DISTINCT FROM r.reconstructed_sha256;
```

Expected: **zero rows**, with the selected artifact count recorded separately.
Cover every artifact, including unclassified files and empty files, before claiming
full raw-integrity validation. For example, repeat by package, then select remaining
rows whose package is null. Do not silently leave a large-resource category untested.

This diagnostic SQL materializes hexadecimal content and can require substantially
more memory than the exporter. Use small batches or select one `source_path` for
large files. For files too large for this approach, use an independent streaming
Parquet reader to concatenate chunks into a controlled temporary file, then run
`Get-FileHash` and compare against both source and artifact hashes. Record any
unverified files as a remaining integrity-validation gap.

Function references: [DuckDB blob functions](https://duckdb.org/docs/stable/sql/functions/blob).

## 8. Validate configured typed rows against real XML and AOT

Build a sample matrix before choosing only convenient objects:

| Area | Include and compare |
| --- | --- |
| Models | Descriptor name, package association, layer and publisher when present |
| Tables | A standard table, custom table and extension; fields, indexes and relations |
| Views/entities | A view and data entity with fields and nested data sources |
| X++ | Class declaration, methods, source with comments/CDATA/non-ASCII text |
| Forms | Nested controls, data sources and control/data-source methods |
| Types | EDT inheritance, base enum, enum extension and extensible-enum values |
| Security | Role, duty, privilege, entry points and permission structures |
| Labels/resources | Multiple languages, label identifiers, binary resource, empty file if available |
| Edge cases | Duplicate names across models, unknown type/property, binary-only package |

For **every configured dataset in scope**:

1. Count its selected nodes directly in the source XML using the configured XPath.
2. Count exported rows for the same artifact.
3. Compare selected names, lexical/raw property values and typed conversions.
4. Check nested ownership through `xml_nodes`, not by joining object names.
5. Review absent/null values against actual XML. Do not assume D365FO defaults
   should have been synthesized.

For example, count table fields directly from a chosen XML file:

```powershell
$TableXml = Join-Path $InputRoot 'MyPackage\MyModel\AxTable\MyTable.xml'
[xml]$Table = Get-Content -LiteralPath $TableXml -Raw
$Fields = $Table.SelectNodes("/*/*[local-name()='Fields']/*")
$Fields.Count
$Fields | ForEach-Object {
    $_.SelectSingleNode("*[local-name()='Name']").InnerText
}
```

Replace the example paths/names with objects actually in your snapshot. Use an
XML reader honoring the declaration if inspecting files with non-default encoding.
The inventory/hash validation always uses bytes, not `Get-Content` text.

In the existing DuckDB session, assuming these datasets exist:

```sql
CREATE VIEW fields AS
SELECT * FROM read_parquet('C:\D365Validation\case01\Export\fields.parquet');
CREATE VIEW nodes AS
SELECT * FROM read_parquet('C:\D365Validation\case01\Export\xml_nodes.parquet');

SELECT a.source_path, f.name, f.field_type, f.extended_data_type,
       f.string_size, f.string_size_raw
FROM fields f JOIN artifacts a USING (artifact_id)
WHERE a.source_path = 'MyPackage/MyModel/AxTable/MyTable.xml'
ORDER BY f.ordinal;

-- Must return zero rows: every field row resolves to its XML node.
SELECT f.node_id FROM fields f
LEFT JOIN nodes n ON n.artifact_id = f.artifact_id AND n.node_id = f.node_id
WHERE n.node_id IS NULL;

-- Must return zero rows: generic XML parents resolve within their artifact.
SELECT n.node_id FROM nodes n
LEFT JOIN nodes p ON p.artifact_id = n.artifact_id AND p.node_id = n.parent_id
WHERE n.parent_id <> n.artifact_id AND p.node_id IS NULL;
```

Repeat node/parent checks and source comparisons for other datasets. Read every
manifest-listed Parquet file, compare its actual row count to the manifest and
check column types/nullability in the independent reader. A dataset with no rows
has no file; confirm from the source that this absence is expected.

Finally, a D365FO developer should open the sampled objects in Visual Studio AOT,
using the same source revision/snapshot. Confirm identity, package/model, explicit
properties and source. Inspect extensions separately. AOT can display inherited,
defaulted or merged properties that are not explicit in raw XML; record that
distinction rather than treating it as an exporter error or silently resolving it.

Special cautions:

- An extensible enum may not have fixed raw values for all members.
- A class extension may be represented as an `AxClass` containing extension
  attributes, not a separate `AxClassExtension` artifact.
- Matching a security root does not prove complete projection of nested permissions.
- Labels remain raw; label IDs are not resolved into display strings in other tables.
- Preserved unknown properties do not imply they have typed analytical columns.

## 9. Expand scope, repeat, and exercise operational behavior

After the small package passes:

1. Expand to the agreed standard/custom/ISV package set and rerun sections 4-8.
2. Record elapsed time, process peak working set and output size on representative
   full-scale input. Set acceptable budgets with the environment owner; synthetic
   row-group tests are not a full-scale memory guarantee.
3. Export the **unchanged** snapshot/profile to a second, fresh output directory.
   Compare the sorted artifact IDs, paths, lengths, chunk counts and hashes.
   Compare typed rows by stable IDs and values, independent of physical row order.
   Manifest timestamps and Parquet binary layouts need not be identical.
4. Against a disposable validation output, rerun without `--replace`: expect
   failure and no change to the original output.
5. Then rerun with `--replace`: expect publication and a retained backup containing
   the original export. Verify both manifests and repeat integrity checks.
6. Verify a known invalid profile returns failure without replacing a previous
   good export. Keep the invalid profile outside the input snapshot.

Never deliberately corrupt, truncate, lock, rename or delete live D365FO metadata
to test failures. Negative tests belong on disposable copies. Do not run multiple
exports concurrently against the same output.

## 10. Sign-off checklist and troubleshooting

Accept only the scope actually proven:

- Package/model/category scope and exclusions approved.
- Frozen input unchanged before/after export.
- Inventory reconciliation and chunk-structure checks have zero unexplained differences.
- Reconstructed hashes agree for every artifact claimed as integrity-validated.
- All manifest datasets independently read and row counts reconciled.
- Typed projections checked against source XML and representative AOT objects.
- Every warning has a disposition; no required source is missing.
- Repeatability, resource budgets and replacement behavior accepted.
- Evidence retained securely, with application/platform version, build and profile identity.

Suggested verdict: **"Validated raw export for [snapshot identity], [package scope],
[profile hash], with [explicit exceptions]; typed datasets [list] verified."**
Do not replace it with an unqualified "all D365FO metadata supported."

| Symptom | Next action |
| --- | --- |
| CLI help succeeds but export fails loading a DLL | Verify the whole deployment, x64 process/native dependencies, executable config and required VC++ runtime |
| Nearly every file is unclassified | Check that input contains package folders; inspect actual topology and rule order |
| Valid XML has no expected typed rows | Compare root/category and configured XPath directly against the source |
| Many typed cells are null with no warning | Check missing selections; null is valid for absent XML properties and does not trigger a conversion warning |
| One column matches several XML nodes | Model it as a child dataset or use a deliberately scalar XPath; do not discard repeated values accidentally |
| Binary-only package | Obtain authorized design-time source or record the unavailable scope; do not infer missing source from binaries |
| Manifest says partial but raw hashes match | Raw integrity and typed/coverage acceptance are different; review warning codes |
| Input drift detected | Recapture a quiescent snapshot and rerun; do not compare different revisions |
| Export fails after creating staging output | Inspect stderr and staging diagnostics; it is incomplete, not a published export |
| Restoration also fails during replacement | Follow the error's exact backup/staging paths and recover under the environment owner's procedure |
