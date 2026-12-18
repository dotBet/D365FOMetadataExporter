using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Parquet;

namespace D365FOMetadataExporter.Tests
{
    public sealed class ExporterTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "d365-export-tests-" + Guid.NewGuid().ToString("N"));
        private string Input => Path.Combine(root, "input");
        private string Output => Path.Combine(root, "output");

        public ExporterTests() { Directory.CreateDirectory(Input); }

        [Fact]
        public void RawBytesRoundTripAcrossChunksAndIndependentReader()
        {
            var bytes = Enumerable.Range(0, 170003).Select(index => (byte)(index % 251)).ToArray();
            Put("P/M/Resources/image.bin", bytes);
            Put("P/M/Resources/empty.bin", Array.Empty<byte>());
            Put("P/M/LabelResources/en-US/Labels.txt", Encoding.UTF8.GetBytes("ID=Hello\n"));
            var result = Export();
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(3, result.Artifacts);
            var paths = Read<string>("artifacts", "source_path");
            var ids = Read<string>("artifacts", "artifact_id");
            var id = ids[Array.IndexOf(paths, "P/M/Resources/image.bin")];
            var chunks = Read<byte[]>("artifact_chunks", "content");
            var chunkIds = Read<string>("artifact_chunks", "artifact_id");
            var indexes = Read<long>("artifact_chunks", "chunk_index");
            var actual = chunks.Select((chunk, index) => new { chunk, index })
                .Where(item => chunkIds[item.index] == id)
                .OrderBy(item => indexes[item.index]).SelectMany(item => item.chunk).ToArray();
            Assert.Equal(bytes, actual);
            Assert.Equal(0L, Read<long>("artifacts", "byte_length")[Array.IndexOf(paths, "P/M/Resources/empty.bin")]);
            using (var sha = SHA256.Create())
                Assert.Equal(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(),
                    Read<string>("artifacts", "sha256")[Array.IndexOf(paths, "P/M/Resources/image.bin")]);
        }

        [Fact]
        public async Task LargeResourcesFlushByteLimitedGroupsAndOversizedXmlIsStillPreserved()
        {
            Put("P/M/Resources/large.bin", new byte[9 * 1024 * 1024]);
            Put("P/M/AxTable/Large.xml", "<AxTable><Source>" + new string('x', 16777216) + "</Source></AxTable>");
            var result = Export();
            Assert.Equal(2, result.ExitCode);
            Assert.Contains("xml-not-projected", File.ReadAllText(Path.Combine(Output, "diagnostics.xml")));
            var content = Read<byte[]>("artifact_chunks", "content");
            Assert.All(content, chunk => Assert.InRange(chunk.Length, 1, 65536));
            Assert.Equal(Read<long>("artifacts", "byte_length").Sum(), content.Sum(chunk => (long)chunk.Length));
            using (var stream = File.OpenRead(Path.Combine(Output, "artifact_chunks.parquet")))
            using (var reader = await ParquetReader.CreateAsync(stream))
            {
                Assert.True(reader.RowGroupCount > 1);
                for (var index = 0; index < reader.RowGroupCount; index++)
                    using (var group = reader.OpenRowGroupReader(index))
                    {
                        Assert.InRange(group.RowCount, 1, 512);
                        var data = await group.ReadColumnAsync(reader.Schema.GetDataFields()
                            .Single(field => field.Name == "content"));
                        Assert.InRange(data.Data.Cast<byte[]>().Sum(chunk => (long)chunk.Length), 1, 4194304 + 65536);
                    }
            }
        }

        [Fact]
        public void TypedMetadataKeepsNamespacesRawValuesSourceAndResolvableParents()
        {
            Put("P/Descriptor/M.xml", "<AxModelInfo><Name>M</Name><Layer>Usr</Layer></AxModelInfo>");
            Put("P/M/AxTable/T.xml", @"<AxTable xmlns='urn:test' xmlns:i='http://www.w3.org/2001/XMLSchema-instance'>
<Name>T</Name><SaveDataPerCompany>Yes</SaveDataPerCompany><Future>retain</Future>
<Fields><AxTableField i:type='AxTableFieldString'><Name>F</Name><StringSize>80</StringSize></AxTableField></Fields>
<Indexes><AxTableIndex><Name>I</Name><AllowDuplicates>No</AllowDuplicates><Fields><AxTableIndexField><DataField>F</DataField></AxTableIndexField></Fields></AxTableIndex></Indexes>
</AxTable>");
            Put("P/M/AxClass/C.xml", "<AxClass><Name>C</Name><SourceCode><Declaration><![CDATA[class C {}]]></Declaration><Methods><Method><Name>run</Name><Source><![CDATA[void run() { info(\"hello\"); }]]></Source></Method></Methods></SourceCode></AxClass>");
            var result = Export();
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(new[] { "T" }, Read<string>("tables", "name"));
            Assert.Equal(new[] { true }, Read<bool>("tables", "save_data_per_company"));
            Assert.Equal(new[] { "Yes" }, Read<string>("tables", "save_data_per_company_raw"));
            Assert.Equal(new long[] { 80 }, Read<long>("fields", "string_size"));
            Assert.Equal(new[] { "AxTableFieldString" }, Read<string>("fields", "field_type"));
            Assert.Equal(new[] { "Usr" }, Read<string>("models", "layer"));
            Assert.Equal("void run() { info(\"hello\"); }", Assert.Single(Read<string>("methods", "source")));
            var nodeIds = new HashSet<string>(Read<string>("xml_nodes", "node_id"));
            Assert.All(Read<string>("fields", "parent_id"), parent => Assert.Contains(parent, nodeIds));
            Assert.Contains("retain", Read<string>("xml_nodes", "leaf_value"));
        }

        [Fact]
        public void DataModelProfileExcludesCodeArtifactsAndKeepsModelProjections()
        {
            Put("P/Descriptor/Model.xml", "<AxModelInfo><Name>M</Name><Layer>Usr</Layer></AxModelInfo>");
            Put("P/M/AxTable/T.xml", @"<AxTable><Name>T</Name><Fields><AxTableField><Name>F</Name></AxTableField></Fields>
<Methods><Method><Name>run</Name><Source><![CDATA[void run() {}]]></Source></Method></Methods></AxTable>");
            Put("P/M/AxClass/C.xml", "<AxClass><Name>C</Name><SourceCode><Declaration>class C {}</Declaration></SourceCode></AxClass>");
            Put("P/M/AxForm/F.xml", "<AxForm><Name>F</Name></AxForm>");
            var configuration = ExportConfiguration.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "config", "data-model.xml"));

            var result = Export(configuration);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(2, result.Artifacts);
            Assert.Equal(new[] { "T" }, Read<string>("tables", "name"));
            Assert.Equal(new[] { "F" }, Read<string>("fields", "name"));
            Assert.DoesNotContain("P/M/AxClass/C.xml", Read<string>("artifacts", "source_path"));
            Assert.DoesNotContain("P/M/AxForm/F.xml", Read<string>("artifacts", "source_path"));
            Assert.False(File.Exists(Path.Combine(Output, "classes.parquet")));
            Assert.False(File.Exists(Path.Combine(Output, "methods.parquet")));
            Assert.False(File.Exists(Path.Combine(Output, "forms.parquet")));
        }

        [Fact]
        public void UnknownMalformedAndBinaryOnlyInputsAreReportedWithoutDataLoss()
        {
            Put("P/M/AxFuture/F.xml", "<AxFuture><Name>F</Name></AxFuture>");
            Put("P/M/AxTable/Bad.xml", "<broken");
            Put("P/Misc/file.xyz", "unclassified");
            Put("Binary/bin/a.dll", "not exported");
            var result = Export();
            Assert.Equal(2, result.ExitCode);
            Assert.Equal(3, result.Artifacts);
            var codes = XDocument.Load(Path.Combine(Output, "diagnostics.xml"))
                .Descendants("warning").Select(element => (string)element.Attribute("code")).ToArray();
            Assert.Contains("no-typed-mapping", codes);
            Assert.Contains("unclassified", codes);
            Assert.Contains("xml-not-projected", codes);
            Assert.Contains("source-unavailable", codes);
            Assert.DoesNotContain(Read<string>("artifacts", "source_path"), path => path.EndsWith(".dll"));
        }

        [Fact]
        public void ConfigControlsDiscoveryTypedMappingsAndExpectedCoverage()
        {
            Put("Pkg/Model/Custom/item.xml", "<Thing><Name>A</Name><Count>bad</Count></Thing>");
            var config = Config(@"<export version='1' profile='custom'>
<discover pattern='^(?&lt;package&gt;[^/]+)/(?&lt;model&gt;[^/]+)/(?&lt;type&gt;Custom)/.+$'/>
<expect type='Missing'/>
<dataset name='custom' type='^Custom$' select='/*'><column name='name' select='Name'/><column name='count' select='Count' type='long'/></dataset>
</export>");
            var result = Export(config);
            Assert.Equal(2, result.ExitCode);
            Assert.Equal(new[] { "A" }, Read<string>("custom", "name"));
            Assert.Equal(new long?[] { null }, Read<long?>("custom", "count"));
            Assert.Equal(new[] { "bad" }, Read<string>("custom", "count_raw"));
            var diagnostics = File.ReadAllText(Path.Combine(Output, "diagnostics.xml"));
            Assert.Contains("expected-type-missing", diagnostics);
            Assert.Contains("invalid-typed-value", diagnostics);
        }

        [Fact]
        public void DuplicateNamesAndExtensionsRemainDistinct()
        {
            Put("P/M/AxTable/T.xml", "<AxTable><Name>T</Name></AxTable>");
            Put("P/Other/AxTable/T.xml", "<AxTable><Name>T</Name></AxTable>");
            Put("P/Other/AxTableExtension/T.Ext.xml", "<AxTableExtension><Name>T.Ext</Name></AxTableExtension>");
            Export();
            Assert.Equal(3, Read<string>("artifacts", "artifact_id").Distinct().Count());
            Assert.Equal(3, Read<string>("tables", "name").Length);
            Assert.Contains("AxTableExtension", Read<string>("artifacts", "artifact_type"));
        }

        [Theory]
        [InlineData("AxView", "views")]
        [InlineData("AxDataEntityView", "data_entities")]
        [InlineData("AxForm", "forms")]
        [InlineData("AxEdtString", "edts")]
        [InlineData("AxEnum", "enums")]
        [InlineData("AxSecurityRole", "security")]
        [InlineData("AxSecurityDuty", "security")]
        [InlineData("AxSecurityPrivilege", "security")]
        public void CommonTypesHaveConfiguredTypedOutputs(string type, string dataset)
        {
            Put("P/M/" + type + "/A.xml", "<" + type + "><Name>A</Name></" + type + ">");
            var result = Export();
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(new[] { "A" }, Read<string>(dataset, "name"));
        }

        [Fact]
        public void CliReturnsDistinctSuccessPartialAndFailureCodes()
        {
            Assert.Equal(0, Cli("--help"));
            Assert.Equal(1, Cli("--invalid"));
            Put("P/M/AxTable/T.xml", "<AxTable><Name>T</Name></AxTable>");
            var args = "--input \"" + Input + "\" --output \"" + Output + "\"";
            Assert.Equal(0, Cli(args));
            Assert.Equal(1, Cli(args));
            Put("P/unknown.txt", "preserve");
            Assert.Equal(2, Cli(args + " --replace"));
            Assert.Equal("partial", (string)XDocument.Load(Path.Combine(Output, "manifest.xml")).Root.Attribute("status"));
        }

        private static int Cli(string args)
        {
            using (var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cli", "D365FOMetadataExporter.Cli.exe"),
                Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(30000))
                {
                    process.Kill();
                    throw new TimeoutException("CLI failed to exit.");
                }
                Task.WaitAll(stdout, stderr);
                return process.ExitCode;
            }
        }

        [Fact]
        public void ReplacementIsExplicitAndFailedExportPreservesPreviousOutput()
        {
            Put("P/M/AxTable/T.xml", "<AxTable><Name>T</Name></AxTable>");
            Export();
            var original = File.ReadAllBytes(Path.Combine(Output, "manifest.xml"));
            Assert.Throws<IOException>(() => Export());
            var invalid = Config(@"<export version='1' profile='bad'>
<discover pattern='^(?&lt;package&gt;[^/]+)/(?&lt;model&gt;[^/]+)/(?&lt;type&gt;AxTable)/.+$'/>
<dataset name='broken' type='.*' select='/*'><column name='bad' select='*'/></dataset></export>");
            Put("P/M/AxTable/T.xml", "<AxTable><Name>T</Name><Other>X</Other></AxTable>");
            Assert.Throws<FormatException>(() => Export(invalid, true));
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(Output, "manifest.xml")));
            var result = Export(replace: true);
            Assert.True(Directory.Exists(result.BackupDirectory));
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(result.BackupDirectory, "manifest.xml")));
        }

        [Fact]
        public void RejectsOverlappingPathsAndUnsafeConfiguration()
        {
            var exporter = new MetadataExporter();
            Assert.Throws<ArgumentException>(() => exporter.Export(new ExportOptions
                { InputDirectory = Input, OutputDirectory = Path.Combine(Input, "export") }));
            Assert.Throws<ArgumentException>(() => exporter.Export(new ExportOptions
                { InputDirectory = Input, OutputDirectory = root }));
            Assert.Throws<FormatException>(() => Config(@"<export version='1' profile='test'>
<discover pattern='(?&lt;package&gt;p)(?&lt;model&gt;m)(?&lt;type&gt;t)'/>
<dataset name='artifacts' type='.*' select='/*'/></export>"));
            Assert.Throws<FormatException>(() => Config(@"<export version='1' profile='test'>
<discover pattern='(?&lt;package&gt;p)(?&lt;model&gt;m)(?&lt;type&gt;t)'/>
<dataset name='custom' type='.*' select='/*'><column name='n' type='long' select='N'/><column name='n_raw' select='N'/></dataset></export>"));
            Assert.Throws<FormatException>(() => Config(@"<export version='1' profile='test'>
<discover pattern='(?&lt;package&gt;p)(?&lt;model&gt;m)(?&lt;type&gt;t)'/>
<dataset name='custom' type='.*' select='count(/*)'/></export>"));
        }

        [Fact]
        public async Task MultipleRowGroupsRemainReadableAndCountsMatchManifest()
        {
            var xml = "<AxTable><Name>T</Name><Fields>" + string.Concat(Enumerable.Range(0, 1300)
                .Select(index => "<Field><Name>F" + index + "</Name><StringSize>10</StringSize></Field>")) + "</Fields></AxTable>";
            Put("P/M/AxTable/T.xml", xml);
            Export();
            Assert.Equal(1300, Read<string>("fields", "name").Length);
            var manifest = XDocument.Load(Path.Combine(Output, "manifest.xml"));
            Assert.Equal("1300", (string)manifest.Root.Element("datasets").Elements("dataset").Single(element =>
                (string)element.Attribute("name") == "fields").Attribute("rows"));
            using (var stream = File.OpenRead(Path.Combine(Output, "fields.parquet")))
            using (var reader = await ParquetReader.CreateAsync(stream))
                Assert.True(reader.RowGroupCount >= 3);
        }

        private ExportResult Export(ExportConfiguration config = null, bool replace = false) =>
            new MetadataExporter().Export(new ExportOptions
            {
                InputDirectory = Input, OutputDirectory = Output,
                Configuration = config ?? ExportConfiguration.Default(), Replace = replace
            });

        private ExportConfiguration Config(string xml)
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllText(path, xml);
            return ExportConfiguration.Load(path);
        }

        private void Put(string relative, string text) => Put(relative, Encoding.UTF8.GetBytes(text));

        private void Put(string relative, byte[] bytes)
        {
            var path = Path.Combine(Input, relative.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, bytes);
        }

        // Parquet.Net is independent of the native ParquetSharp implementation under test.
        private T[] Read<T>(string dataset, string columnName)
        {
            var values = new List<T>();
            using (var stream = File.OpenRead(Path.Combine(Output, dataset + ".parquet")))
            using (var reader = ParquetReader.CreateAsync(stream).GetAwaiter().GetResult())
            {
                var field = reader.Schema.GetDataFields().Single(column => column.Name == columnName);
                for (var index = 0; index < reader.RowGroupCount; index++)
                    using (var group = reader.OpenRowGroupReader(index))
                        values.AddRange(group.ReadColumnAsync(field).GetAwaiter().GetResult().Data.Cast<T>());
            }
            return values.ToArray();
        }

        public void Dispose()
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
