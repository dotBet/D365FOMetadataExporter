using System;
using System.IO;
using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using D365FOMetadataExporter;

namespace D365FOMetadataExporter.Benchmarks
{
    internal static class Program
    {
        private static void Main(string[] args) =>
            BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }

    public enum ExportWorkload
    {
        ManySmallXml,
        LargeXml,
        RawBinary
    }

    [MemoryDiagnoser]
    public class ExportBenchmarks
    {
        private const int SmallFileCount = 250;
        private const int FieldsPerSmallFile = 20;
        private const int FieldsInLargeFile = 5000;
        private const int RawFileCount = 32;
        private const int RawFileSize = 524288;

        private string root;
        private string input;
        private string output;
        private ExportConfiguration configuration;
        private long expectedArtifacts;

        [Params(ExportWorkload.ManySmallXml, ExportWorkload.LargeXml, ExportWorkload.RawBinary)]
        public ExportWorkload Workload { get; set; }

        [GlobalSetup]
        public void Setup()
        {
            root = Path.Combine(Path.GetTempPath(), "d365-export-bench-" + Guid.NewGuid().ToString("N"));
            input = Path.Combine(root, "input");
            Directory.CreateDirectory(input);
            configuration = ExportConfiguration.Default();

            switch (Workload)
            {
                case ExportWorkload.ManySmallXml:
                    CreateSmallXmlFiles();
                    expectedArtifacts = SmallFileCount;
                    break;
                case ExportWorkload.LargeXml:
                    CreateLargeXmlFile();
                    expectedArtifacts = 1;
                    break;
                case ExportWorkload.RawBinary:
                    CreateRawFiles();
                    expectedArtifacts = RawFileCount;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(Workload), Workload, "Unknown benchmark workload.");
            }
        }

        [IterationSetup]
        public void PrepareOutput()
        {
            output = Path.Combine(root, "output");
        }

        [IterationCleanup]
        public void RemoveOutput()
        {
            if (Directory.Exists(output)) Directory.Delete(output, true);
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }

        [Benchmark]
        public long Export()
        {
            var result = new MetadataExporter().Export(new ExportOptions
            {
                InputDirectory = input,
                OutputDirectory = output,
                Configuration = configuration
            });
            if (result.Artifacts != expectedArtifacts)
                throw new InvalidOperationException("Benchmark export produced an unexpected artifact count.");
            return result.Artifacts;
        }

        private void CreateSmallXmlFiles()
        {
            var directory = Path.Combine(input, "Package", "Model", "AxTable");
            Directory.CreateDirectory(directory);
            for (var file = 0; file < SmallFileCount; file++)
            {
                var xml = CreateTableXml("Table" + file, FieldsPerSmallFile);
                File.WriteAllText(Path.Combine(directory, "Table" + file + ".xml"), xml);
            }
        }

        private void CreateLargeXmlFile()
        {
            var directory = Path.Combine(input, "Package", "Model", "AxTable");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "LargeTable.xml"),
                CreateTableXml("LargeTable", FieldsInLargeFile));
        }

        private void CreateRawFiles()
        {
            var directory = Path.Combine(input, "Package", "Model", "Resources");
            Directory.CreateDirectory(directory);
            var random = new Random(1729);
            for (var file = 0; file < RawFileCount; file++)
            {
                var bytes = new byte[RawFileSize];
                random.NextBytes(bytes);
                File.WriteAllBytes(Path.Combine(directory, "resource" + file + ".bin"), bytes);
            }
        }

        private static string CreateTableXml(string tableName, int fieldCount)
        {
            var xml = new StringBuilder(fieldCount * 90);
            xml.Append("<AxTable><Name>").Append(tableName).Append("</Name><Fields>");
            for (var field = 0; field < fieldCount; field++)
            {
                xml.Append("<AxTableField><Name>Field").Append(field)
                    .Append("</Name><StringSize>80</StringSize></AxTableField>");
            }
            return xml.Append("</Fields></AxTable>").ToString();
        }
    }
}
