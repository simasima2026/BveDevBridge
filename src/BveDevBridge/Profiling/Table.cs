using System;
using System.Collections.Generic;
using System.Linq;

namespace BveDevBridge.Profiling
{
    /// <summary>One definition of the columns for both the CSV file and the short ranking sent over UDP.</summary>
    internal sealed class Table<T>
    {
        private readonly List<KeyValuePair<string, Func<T, object>>> columns = new List<KeyValuePair<string, Func<T, object>>>();

        public Table<T> Column(string name, Func<T, object> read)
        {
            columns.Add(new KeyValuePair<string, Func<T, object>>(name, read));
            return this;
        }

        public string Csv(IEnumerable<T> rows)
            => ProfileFiles.Csv(columns.Select(c => c.Key).ToArray(), rows.Select(r => columns.Select(c => c.Value(r)).ToArray()));

        /// <summary>The <paramref name="top"/> rows with the largest value of a numeric column (rows without a value last).</summary>
        public List<Dictionary<string, object>> Top(IEnumerable<T> rows, string sort, int top)
        {
            int i = columns.FindIndex(c => c.Key == sort);
            if (i < 0) throw new BridgeException(BridgeException.Codes.BadRequest, "sort must be one of: " + string.Join(", ", columns.Select(c => c.Key)));
            Func<T, object> read = columns[i].Value;
            return rows.OrderByDescending(r => Number(read(r))).Take(top).Select(Row).ToList();
        }

        public Dictionary<string, object> Row(T row)
        {
            var d = new Dictionary<string, object>();
            foreach (KeyValuePair<string, Func<T, object>> c in columns) d[c.Key] = c.Value(row);
            return d;
        }

        private static double Number(object o)
        {
            switch (o)
            {
                case int i: return i;
                case long l: return l;
                case double d: return d;
                case bool b: return b ? 1 : 0;
                default: return double.NegativeInfinity;
            }
        }
    }
}
