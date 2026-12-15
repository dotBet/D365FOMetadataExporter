using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;

namespace D365FOMetadataExporter
{
    public sealed class ExportConfiguration
    {
        internal string Profile { get; private set; }
        internal List<Regex> Exclusions { get; } = new List<Regex>();
        internal List<Regex> Discovery { get; } = new List<Regex>();
        internal List<DatasetMapping> Datasets { get; } = new List<DatasetMapping>();
        internal List<string> ExpectedTypes { get; } = new List<string>();
        internal string Xml { get; private set; }

        public static ExportConfiguration Load(string path)
        {
            using (var stream = File.OpenRead(path))
                return Read(stream);
        }

        public static ExportConfiguration Default()
        {
            using (var stream = typeof(ExportConfiguration).Assembly.GetManifestResourceStream(
                "D365FOMetadataExporter.default.xml"))
                return Read(stream);
        }

        internal static XmlReaderSettings ReaderSettings(long maxCharacters = 16777216) =>
            new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = maxCharacters
            };

        private static ExportConfiguration Read(Stream stream)
        {
            XDocument document;
            using (var reader = XmlReader.Create(stream, ReaderSettings()))
                document = XDocument.Load(reader);
            var root = document.Root;
            if (root == null || root.Name != "export" || (string)root.Attribute("version") != "1")
                throw new FormatException("Configuration requires <export version=\"1\">.");
            ValidateAttributes(root, "version", "profile");
            var config = new ExportConfiguration
            {
                Profile = Required(root, "profile"),
                Xml = document.ToString()
            };
            foreach (var element in root.Elements("exclude"))
            {
                ValidateAttributes(element, "pattern");
                config.Exclusions.Add(Pattern(Required(element, "pattern")));
            }
            foreach (var element in root.Elements("discover"))
            {
                ValidateAttributes(element, "pattern");
                var regex = Pattern(Required(element, "pattern"));
                foreach (var group in new[] { "package", "model", "type" })
                    if (!regex.GetGroupNames().Contains(group))
                        throw new FormatException("Discovery patterns require package, model and type groups.");
                config.Discovery.Add(regex);
            }
            if (config.Discovery.Count == 0)
                throw new FormatException("At least one discovery rule is required.");
            foreach (var element in root.Elements("expect"))
            {
                ValidateAttributes(element, "type");
                config.ExpectedTypes.Add(Required(element, "type"));
            }
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "artifacts", "artifact_chunks", "xml_nodes" };
            foreach (var element in root.Elements("dataset"))
            {
                ValidateAttributes(element, "name", "type", "select");
                if (element.Elements().Any(child => child.Name != "column"))
                    throw new FormatException("Dataset children must be columns.");
                var mapping = new DatasetMapping
                {
                    Name = Required(element, "name"),
                    ArtifactType = Pattern(Required(element, "type")),
                    Select = Required(element, "select")
                };
                if (!Regex.IsMatch(mapping.Name, "^[a-z][a-z0-9_]{0,63}$") || !reserved.Add(mapping.Name))
                    throw new FormatException("Dataset names must be unique, safe lower-case identifiers.");
                if (XPathExpression.Compile(mapping.Select).ReturnType != XPathResultType.NodeSet)
                    throw new FormatException("Dataset XPath must select XML elements.");
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { "artifact_id", "node_id", "parent_id", "node_path", "ordinal" };
                foreach (var field in element.Elements("column"))
                {
                    ValidateAttributes(field, "name", "select", "type");
                    var column = new ColumnMapping
                    {
                        Name = Required(field, "name"),
                        Select = Required(field, "select"),
                        Type = (string)field.Attribute("type") ?? "string"
                    };
                    if (!Regex.IsMatch(column.Name, "^[a-z][a-z0-9_]{0,63}$") || !names.Add(column.Name))
                        throw new FormatException("Column names must be unique, safe lower-case identifiers.");
                    if (column.Type != "string" && column.Type != "long" && column.Type != "bool")
                        throw new FormatException("Column types must be string, long or bool.");
                    if (column.Type != "string" && !names.Add(column.Name + "_raw"))
                        throw new FormatException("Generated raw column name conflicts with another column.");
                    XPathExpression.Compile(column.Select);
                    mapping.Columns.Add(column);
                }
                config.Datasets.Add(mapping);
            }
            foreach (var element in root.Elements())
                if (!new[] { "exclude", "discover", "expect", "dataset" }.Contains(element.Name.LocalName)
                    || element.Name.Namespace != XNamespace.None)
                    throw new FormatException("Unknown configuration element: " + element.Name);
            return config;
        }

        private static void ValidateAttributes(XElement element, params string[] allowed)
        {
            if (element.Attributes().Any(attribute => attribute.Name.Namespace != XNamespace.None ||
                !allowed.Contains(attribute.Name.LocalName)))
                throw new FormatException("Unknown attribute on configuration element: " + element.Name);
            if (element.Name != "export" && element.Name != "dataset" && element.HasElements)
                throw new FormatException("Unexpected configuration children: " + element.Name);
        }

        private static string Required(XElement element, string name)
        {
            var value = (string)element.Attribute(name);
            if (string.IsNullOrWhiteSpace(value))
                throw new FormatException("Missing configuration attribute: " + name);
            return value;
        }

        private static Regex Pattern(string pattern) =>
            new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
    }

    internal sealed class DatasetMapping
    {
        internal string Name;
        internal Regex ArtifactType;
        internal string Select;
        internal List<ColumnMapping> Columns { get; } = new List<ColumnMapping>();
    }

    internal sealed class ColumnMapping
    {
        internal string Name;
        internal string Select;
        internal string Type;
    }
}
