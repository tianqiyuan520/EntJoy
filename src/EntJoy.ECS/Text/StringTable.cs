using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EntJoy.ECS
{
    /// <summary>
    /// World 拥有的只增文本表。宿主线程调用；GetOrAdd 在表内去重，Get 只接受本表发出的 ID。
    /// 数值 ID 在恢复同一 World 快照时保持不变，不同 World 的表互不影响。
    /// </summary>
    public sealed class StringTable
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private readonly List<string> _strings = new();
        private readonly Dictionary<string, StringId> _ids = new(StringComparer.Ordinal);

        internal StringTable() { }

        public int Count => _strings.Count;

        public StringId GetOrAdd(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_ids.TryGetValue(value, out StringId existing)) return existing;
            try
            {
                StrictUtf8.GetByteCount(value);
            }
            catch (EncoderFallbackException ex)
            {
                throw new ArgumentException("Text must not contain an unpaired UTF-16 surrogate.", nameof(value), ex);
            }
            if (_strings.Count == int.MaxValue)
                throw new InvalidOperationException("String table reached the StringId capacity.");

            var id = new StringId(_strings.Count + 1);
            _strings.Add(value);
            _ids.Add(value, id);
            return id;
        }

        public string Get(StringId id)
        {
            if (!TryGet(id, out string value))
                throw new ArgumentOutOfRangeException(nameof(id), "StringId " + id.Value + " is not present in this world's string table.");
            return value;
        }

        public bool TryGet(StringId id, out string value)
        {
            if (id.Value > 0 && id.Value <= _strings.Count)
            {
                value = _strings[id.Value - 1];
                return true;
            }
            value = null;
            return false;
        }

        public bool TryGetId(string value, out StringId id)
        {
            ArgumentNullException.ThrowIfNull(value);
            return _ids.TryGetValue(value, out id);
        }

        internal string[] CaptureEntries() => _strings.ToArray();

        internal static StringTable FromEntries(string[] entries)
        {
            var table = new StringTable();
            if (entries == null) return table;
            foreach (string value in entries)
            {
                if (value == null) throw new InvalidDataException("Snapshot string table contains a null string.");
                try
                {
                    StrictUtf8.GetByteCount(value);
                }
                catch (EncoderFallbackException ex)
                {
                    throw new InvalidDataException("Snapshot string table contains an unpaired UTF-16 surrogate.", ex);
                }
                if (table._strings.Count == int.MaxValue)
                    throw new InvalidDataException("Snapshot string table exceeds the StringId capacity.");
                if (!table._ids.TryAdd(value, new StringId(table._strings.Count + 1)))
                    throw new InvalidDataException("Snapshot string table contains a duplicate string.");
                table._strings.Add(value);
            }
            return table;
        }
    }
}
