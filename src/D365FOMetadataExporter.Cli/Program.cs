using System;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.XPath;

namespace D365FOMetadataExporter.Cli
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            try
            {
                var options = new ExportOptions();
                string config = null;
                for (var index = 0; index < args.Length; index++)
                {
                    switch (args[index])
                    {
                        case "--help":
                        case "-h":
                            Console.WriteLine("D365FOMetadataExporter.Cli --input <packages> --output <directory> [--config <xml>] [--replace]");
                            Console.WriteLine("Exit codes: 0 complete for discovered input; 2 partial (see diagnostics.xml); 1 failure.");
                            return 0;
                        case "--replace": options.Replace = true; break;
                        case "--input": options.InputDirectory = Value(args, ref index); break;
                        case "--output": options.OutputDirectory = Value(args, ref index); break;
                        case "--config": config = Value(args, ref index); break;
                        default: throw new ArgumentException("Unknown option: " + args[index]);
                    }
                }
                if (config != null) options.Configuration = ExportConfiguration.Load(config);
                var result = new MetadataExporter().Export(options, Console.WriteLine);
                Console.WriteLine("Artifacts: {0}; warnings: {1}. See manifest.xml and diagnostics.xml.",
                    result.Artifacts, result.Warnings);
                if (result.BackupDirectory != null)
                    Console.WriteLine("Previous export retained at: " + result.BackupDirectory);
                return result.ExitCode;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException ||
                ex is UnauthorizedAccessException || ex is FormatException || ex is XmlException ||
                ex is XPathException || ex is RegexMatchTimeoutException || ex is SecurityException ||
                ex is AggregateException || ex is ParquetSharp.ParquetException ||
                ex is DllNotFoundException || ex is BadImageFormatException || ex is TypeInitializationException)
            {
                Console.Error.WriteLine(ex);
                Console.Error.WriteLine("Export failed. Any reported staging directory is incomplete and has not been published.");
                return 1;
            }
        }

        private static string Value(string[] args, ref int index)
        {
            if (++index >= args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Missing option value.");
            return args[index];
        }
    }
}
