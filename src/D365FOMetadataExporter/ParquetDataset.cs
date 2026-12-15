using System;
using System.Collections.Generic;
using System.Linq;
using ParquetSharp;

namespace D365FOMetadataExporter
{
    internal sealed class ParquetDataset : IDisposable
    {
        private readonly ParquetFileWriter writer;
        private readonly Column[] columns;
        private readonly List<object[]> rows = new List<object[]>();
        private long bufferedBytes;
        internal long Count { get; private set; }
        internal Column[] Columns => columns;

        internal ParquetDataset(string path, params Column[] columns)
        {
            this.columns = columns;
            writer = new ParquetFileWriter(path, columns, Compression.Snappy);
        }

        internal void Add(params object[] row)
        {
            if (row.Length != columns.Length)
                throw new ArgumentException("Row does not match the dataset schema.");
            rows.Add(row);
            foreach (var value in row)
                bufferedBytes += value is string text ? text.Length * 2L :
                    value is byte[] bytes ? bytes.Length : 16;
            Count++;
            if (rows.Count >= 512 || bufferedBytes >= 4194304)
                Flush();
        }

        private void Flush()
        {
            if (rows.Count == 0) return;
            using (var group = writer.AppendRowGroup())
            {
                for (var index = 0; index < columns.Length; index++)
                {
                    var values = rows.Select(row => row[index]).ToArray();
                    var type = columns[index].LogicalSystemType;
                    using (var column = group.NextColumn())
                    {
                        if (type == typeof(string))
                            Write(column, values.Cast<string>().ToArray());
                        else if (type == typeof(byte[]))
                            Write(column, values.Cast<byte[]>().ToArray());
                        else if (type == typeof(long))
                            Write(column, values.Cast<long>().ToArray());
                        else if (type == typeof(long?))
                            Write(column, values.Select(value => (long?)value).ToArray());
                        else if (type == typeof(bool?))
                            Write(column, values.Select(value => (bool?)value).ToArray());
                        else throw new InvalidOperationException("Unsupported column type: " + type);
                    }
                }
            }
            rows.Clear();
            bufferedBytes = 0;
        }

        private static void Write<T>(ColumnWriter column, T[] values)
        {
            using (var logical = column.LogicalWriter<T>())
                logical.WriteBatch(values);
        }

        public void Dispose()
        {
            try
            {
                Flush();
                writer.Close();
            }
            finally { writer.Dispose(); }
        }
    }
}
