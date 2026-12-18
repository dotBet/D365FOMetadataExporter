using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;
using ParquetSharp;

namespace D365FOMetadataExporter
{
    public sealed class ExportOptions
    {
        public string InputDirectory { get; set; }
        public string OutputDirectory { get; set; }
        public bool Replace { get; set; }
        public ExportConfiguration Configuration { get; set; } = ExportConfiguration.Default();
    }

    public sealed class ExportResult
    {
        public long Artifacts { get; internal set; }
        public long Warnings { get; internal set; }
        public string BackupDirectory { get; internal set; }
        public int ExitCode => Warnings == 0 ? 0 : 2;
    }

    public sealed class MetadataExporter
    {
        public ExportResult Export(ExportOptions options, Action<string> progress = null)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (options.Configuration == null) throw new ArgumentException("Configuration is required.");
            var input = FullPath(options.InputDirectory);
            var output = FullPath(options.OutputDirectory);
            if (!Directory.Exists(input)) throw new DirectoryNotFoundException(input);
            if (IsWithin(input, output) || IsWithin(output, input))
                throw new ArgumentException("Input and output must not overlap.");
            RejectReparseAncestors(input);
            RejectReparseAncestors(output);
            if (File.Exists(output)) throw new IOException("Output is a file: " + output);
            if (Directory.Exists(output))
            {
                if (!options.Replace) throw new IOException("Output exists; use --replace explicitly.");
                var previous = Path.Combine(output, "manifest.xml");
                if (!File.Exists(previous) || LoadXml(previous).Root?.Name != "metadata-export")
                    throw new IOException("Refusing to replace a directory without an exporter manifest.");
            }
            var parent = Path.GetDirectoryName(output);
            Directory.CreateDirectory(parent);
            var stage = Path.Combine(parent, "." + Path.GetFileName(output) + ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            progress?.Invoke("Staging output: " + stage);
            var result = new ExportResult();
            using (var session = new ExportSession(stage, options.Configuration, result))
            {
                session.Run(input, progress);
            }
            // Move only directories owned by this export; retain the old export for recovery.
            if (Directory.Exists(output))
            {
                var backup = output + ".backup-" + Guid.NewGuid().ToString("N");
                Directory.Move(output, backup);
                result.BackupDirectory = backup;
                try { Directory.Move(stage, output); }
                catch (Exception publicationError) when (publicationError is IOException || publicationError is UnauthorizedAccessException)
                {
                    try { Directory.Move(backup, output); }
                    catch (Exception recoveryError) when (recoveryError is IOException || recoveryError is UnauthorizedAccessException)
                    {
                        throw new IOException("Publication and restoration failed. Previous export: " + backup +
                            "; staging output: " + stage + ". Restore the previous export manually.",
                            new AggregateException(publicationError, recoveryError));
                    }
                    throw new IOException("Publication failed; previous export restored. Staging output: " + stage,
                        publicationError);
                }
            }
            else Directory.Move(stage, output);
            return result;
        }

        private static string FullPath(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Input and output paths are required.");
            var path = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (path.Length < 4 || path == Path.GetPathRoot(path)?.TrimEnd('\\'))
                throw new ArgumentException("A filesystem root cannot be an export path.");
            return path;
        }

        private static bool IsWithin(string child, string parent) =>
            child.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static void RejectReparseAncestors(string path)
        {
            for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
                if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse-point paths are not supported: " + directory.FullName);
        }

        internal static XDocument LoadXml(string path)
        {
            using (var reader = XmlReader.Create(path, ExportConfiguration.ReaderSettings()))
                return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
    }

    internal sealed class ExportSession : IDisposable
    {
        private readonly string output;
        private readonly ExportConfiguration config;
        private readonly ExportResult result;
        private readonly SHA256 idHasher = SHA256.Create();
        private readonly Dictionary<string, ParquetDataset> datasets = new Dictionary<string, ParquetDataset>();
        private readonly XmlWriter diagnostics;
        private readonly HashSet<string> types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> packages = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly Column[] artifactChunkColumns =
        {
            new Column<string>("artifact_id"), new Column<long>("chunk_index"), new Column<byte[]>("content")
        };
        private readonly Column[] artifactColumns =
        {
            new Column<string>("artifact_id"), new Column<string>("package"), new Column<string>("model"),
            new Column<string>("artifact_type"), new Column<string>("name"), new Column<string>("source_path"),
            new Column<long>("byte_length"), new Column<long>("chunk_count"), new Column<string>("sha256")
        };
        private readonly Column[] xmlNodeColumns =
        {
            new Column<string>("artifact_id"), new Column<string>("node_id"), new Column<string>("parent_id"),
            new Column<string>("node_path"), new Column<long>("ordinal"), new Column<string>("expanded_name"),
            new Column<string>("leaf_value")
        };
        private long excluded;
        private bool closed;

        internal ExportSession(string output, ExportConfiguration config, ExportResult result)
        {
            this.output = output;
            this.config = config;
            this.result = result;
            diagnostics = XmlWriter.Create(Path.Combine(output, "diagnostics.xml"),
                new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) });
            diagnostics.WriteStartElement("diagnostics");
        }

        private ParquetDataset Dataset(string name, params Column[] columns)
        {
            if (!datasets.TryGetValue(name, out var dataset))
            {
                dataset = new ParquetDataset(Path.Combine(output, name + ".parquet"), columns);
                datasets.Add(name, dataset);
            }
            return dataset;
        }

        internal void Run(string input, Action<string> progress)
        {
            foreach (var path in Files(input, input))
            {
                var relative = path.Substring(input.Length + 1).Replace('\\', '/');
                var separator = relative.IndexOf('/');
                var package = separator >= 0 ? relative.Substring(0, separator) : null;
                if (package != null && !packages.ContainsKey(package)) packages.Add(package, 0);
                if (config.Exclusions.Any(regex => regex.IsMatch(relative)))
                {
                    excluded++;
                    continue;
                }
                string model = null, type = null;
                foreach (var rule in config.Discovery)
                {
                    var match = rule.Match(relative);
                    if (!match.Success) continue;
                    package = match.Groups["package"].Value;
                    model = match.Groups["model"].Value;
                    type = match.Groups["type"].Value;
                    if (string.IsNullOrWhiteSpace(package) || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(type))
                        throw new FormatException("Matched discovery rules must supply nonempty package, model and type: " + relative);
                    break;
                }
                if (type == null)
                {
                    type = "Unclassified";
                    Warn(relative, "unclassified", "Preserved raw; no discovery rule matched.");
                }
                else
                {
                    types.Add(type);
                    if (!packages.ContainsKey(package)) packages.Add(package, 0);
                    if (type != "Descriptor") packages[package]++;
                }
                var artifact = Id(relative);
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Preserve(stream, relative, artifact, package, model, type);
                    if (Path.GetExtension(path).Equals(".xml", StringComparison.OrdinalIgnoreCase))
                    {
                        stream.Position = 0;
                        Project(stream, relative, artifact, type);
                    }
                }
                result.Artifacts++;
                progress?.Invoke("Exported " + relative);
            }
            if (result.Artifacts == 0) Warn("", "empty-input", "No design-time artifacts were exported.");
            foreach (var package in packages.Where(item => item.Value == 0))
                Warn(package.Key, "source-unavailable", "No classified design-time content; package may be incomplete or binary-only.");
            foreach (var expected in config.ExpectedTypes.Where(type => !types.Contains(type)))
                Warn("", "expected-type-missing", "Configured expected type was not discovered: " + expected);
            CloseDatasets();
            var manifest = new XElement("metadata-export",
                new XAttribute("schema-version", "1"),
                new XAttribute("profile", config.Profile),
                new XAttribute("status", result.ExitCode == 0 ? "complete-for-discovered-input" : "partial"),
                new XAttribute("artifacts", result.Artifacts),
                new XAttribute("warnings", result.Warnings),
                new XAttribute("excluded-files", excluded),
                new XAttribute("created-utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)),
                new XElement("coverage", "Raw files matched or preserved as unclassified; no claim of complete installed AOT or effective metadata. Typed projections are selective. Real-world package coverage has not been certified."),
                new XElement("datasets", datasets.Select(item =>
                    new XElement("dataset", new XAttribute("name", item.Key),
                        new XAttribute("file", item.Key + ".parquet"), new XAttribute("rows", item.Value.Count),
                        item.Value.Columns.Select(column => new XElement("column",
                            new XAttribute("name", column.Name),
                            new XAttribute("type", column.LogicalSystemType.ToString())))))),
                new XElement("configuration", XElement.Parse(config.Xml)));
            manifest.Save(Path.Combine(output, "manifest.xml"));
        }

        private IEnumerable<string> Files(string directory, string input)
        {
            // Do not follow links outside the supplied tree or into directory cycles.
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Warn(entry.Substring(input.Length + 1), "reparse-point", "Not followed or exported.");
                    continue;
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    foreach (var file in Files(entry, input)) yield return file;
                }
                else yield return entry;
            }
        }

        private void Preserve(Stream stream, string relative, string id, string package, string model, string type)
        {
            var chunks = Dataset("artifact_chunks", artifactChunkColumns);
            long length = 0, index = 0;
            string hash;
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[65536];
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    var chunk = new byte[count];
                    Buffer.BlockCopy(buffer, 0, chunk, 0, count);
                    sha.TransformBlock(chunk, 0, count, null, 0);
                    chunks.Add(id, index++, chunk);
                    length += count;
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                hash = Hex(sha.Hash);
            }
            Dataset("artifacts", artifactColumns)
                .Add(id, package, model, type, Path.GetFileNameWithoutExtension(relative), relative, length, index, hash);
        }

        private void Project(Stream stream, string relative, string artifact, string type)
        {
            XDocument document;
            try
            {
                using (var reader = XmlReader.Create(stream, ExportConfiguration.ReaderSettings()))
                    document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            }
            catch (XmlException ex)
            {
                Warn(relative, "xml-not-projected", ex.Message);
                return;
            }
            var root = document.Root;
            if (root == null) return;
            var identities = new Dictionary<XElement, NodeIdentity>();
            var stack = new Stack<NodeWorkItem>();
            stack.Push(new NodeWorkItem(root, "/0", artifact, 0L));
            var nodes = Dataset("xml_nodes", xmlNodeColumns);
            while (stack.Count > 0)
            {
                var item = stack.Pop();
                var element = item.Element;
                var identity = new NodeIdentity
                {
                    Path = item.Path,
                    Id = Id(artifact + item.Path),
                    ParentId = item.ParentId,
                    Ordinal = item.Ordinal
                };
                identities.Add(element, identity);
                nodes.Add(artifact, identity.Id, identity.ParentId, identity.Path, identity.Ordinal,
                    element.Name.ToString(), element.HasElements ? null : element.Value);
                var children = element.Elements().ToArray();
                for (var index = children.Length - 1; index >= 0; index--)
                    stack.Push(new NodeWorkItem(children[index], item.Path + "/" + index, identity.Id, index));
            }
            var hasMappings = false;
            foreach (var mapping in config.Datasets)
            {
                if (!mapping.ArtifactType.IsMatch(type)) continue;
                hasMappings = true;
                datasets.TryGetValue(mapping.Name, out var dataset);
                var valueCount = 5;
                foreach (var column in mapping.Columns)
                    valueCount += column.Type == "string" ? 1 : 2;
                Column[] columns = null;
                if (dataset == null)
                {
                    var schema = new List<Column>
                    {
                        new Column<string>("artifact_id"), new Column<string>("node_id"),
                        new Column<string>("parent_id"), new Column<string>("node_path"), new Column<long>("ordinal")
                    };
                    foreach (var column in mapping.Columns)
                    {
                        schema.Add(column.Type == "long" ? (Column)new Column<long?>(column.Name) :
                            column.Type == "bool" ? new Column<bool?>(column.Name) : new Column<string>(column.Name));
                        if (column.Type != "string") schema.Add(new Column<string>(column.Name + "_raw"));
                    }
                    columns = schema.ToArray();
                }
                foreach (var selected in (System.Collections.IEnumerable)document.XPathEvaluate(mapping.Select))
                {
                    if (!(selected is XElement element))
                        throw new FormatException("Dataset XPath must select XML elements: " + mapping.Select);
                    var identity = identities[element];
                    var values = new object[valueCount];
                    values[0] = artifact;
                    values[1] = identity.Id;
                    values[2] = identity.ParentId;
                    values[3] = identity.Path;
                    values[4] = identity.Ordinal;
                    var valueIndex = 5;
                    foreach (var column in mapping.Columns)
                    {
                        var raw = SelectValue(element, column.Select);
                        values[valueIndex++] = ConvertValue(raw, column.Type, relative, mapping.Name + "." + column.Name);
                        if (column.Type != "string") values[valueIndex++] = raw;
                    }
                    if (dataset == null)
                        dataset = Dataset(mapping.Name, columns);
                    dataset.Add(values);
                }
            }
            if (!hasMappings && type.StartsWith("Ax", StringComparison.OrdinalIgnoreCase))
                Warn(relative, "no-typed-mapping", "Preserved raw and XML nodes; no typed dataset is configured.");
        }

        private static string SelectValue(XElement element, string expression)
        {
            var value = element.XPathEvaluate(expression);
            if (!(value is System.Collections.IEnumerable sequence) || value is string)
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            var iterator = sequence.GetEnumerator();
            try
            {
                if (!iterator.MoveNext()) return null;
                var selected = iterator.Current;
                if (iterator.MoveNext())
                    throw new FormatException("Column XPath matched multiple values: " + expression);
                if (selected is XElement child) return child.Value;
                if (selected is XAttribute attribute) return attribute.Value;
                return Convert.ToString(selected, CultureInfo.InvariantCulture);
            }
            finally
            {
                (iterator as IDisposable)?.Dispose();
            }
        }

        private object ConvertValue(string raw, string type, string path, string column)
        {
            if (type == "string" || raw == null) return raw;
            if (type == "long" && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                return number;
            if (type == "bool")
            {
                var value = raw.Trim();
                if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) || value == "1") return true;
                if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "no", StringComparison.OrdinalIgnoreCase) || value == "0") return false;
            }
            Warn(path, "invalid-typed-value", column + ": raw value preserved; typed value is null.");
            return null;
        }

        private void Warn(string path, string code, string message)
        {
            result.Warnings++;
            diagnostics.WriteStartElement("warning");
            diagnostics.WriteAttributeString("path", path);
            diagnostics.WriteAttributeString("code", code);
            diagnostics.WriteString(message);
            diagnostics.WriteEndElement();
        }

        private string Id(string value) => Hex(idHasher.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value)));

        private static string Hex(byte[] value)
        {
            const string digits = "0123456789abcdef";
            var characters = new char[value.Length * 2];
            for (var index = 0; index < value.Length; index++)
            {
                characters[index * 2] = digits[value[index] >> 4];
                characters[index * 2 + 1] = digits[value[index] & 15];
            }
            return new string(characters);
        }

        private void CloseDatasets()
        {
            if (closed) return;
            closed = true;
            var failures = new List<Exception>();
            foreach (var dataset in datasets.Values)
            {
                try { dataset.Dispose(); }
                catch (Exception ex) { failures.Add(ex); }
            }
            if (failures.Count > 0) throw new AggregateException("Failed to finalize Parquet datasets.", failures);
        }

        public void Dispose()
        {
            try { CloseDatasets(); }
            finally
            {
                try { idHasher.Dispose(); }
                finally
                {
                    diagnostics.WriteEndElement();
                    diagnostics.Dispose();
                }
            }
        }

        private struct NodeWorkItem
        {
            internal readonly XElement Element;
            internal readonly string Path;
            internal readonly string ParentId;
            internal readonly long Ordinal;

            internal NodeWorkItem(XElement element, string path, string parentId, long ordinal)
            {
                Element = element;
                Path = path;
                ParentId = parentId;
                Ordinal = ordinal;
            }
        }

        private struct NodeIdentity
        {
            internal string Id;
            internal string ParentId;
            internal string Path;
            internal long Ordinal;
        }
    }
}
