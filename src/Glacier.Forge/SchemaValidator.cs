using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Glacier.Forge;

public enum DatabaseType 
{ 
    SqlServer, 
    Postgres 
}

public sealed class ColumnSchema
{
    private string _dataType = string.Empty;
    public int Index { get; set; }
    public string ColumnName { get; set; } = string.Empty;
    
    public string DataType 
    { 
        get => _dataType; 
        set 
        { 
            _dataType = value; 
            DataTypeLower = value.ToLowerInvariant(); 
        } 
    }
    
    public string DataTypeLower { get; private set; } = string.Empty;
    public bool IsNullable { get; set; }
    public int MaxLength { get; set; }
}

public sealed class SchemaValidator
{
    private readonly TrieNode _root = new();

    public void LoadSchema(IEnumerable<ColumnSchema> columns, Dictionary<string, string>? customMappings = null)
    {
        var columnLookup = new Dictionary<string, ColumnSchema>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in columns)
        {
            columnLookup[col.ColumnName] = col;
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(col.ColumnName);
            Insert(bytes, col);
        }

        if (customMappings != null)
        {
            foreach (var (jsonKey, dbColumnName) in customMappings)
            {
                if (columnLookup.TryGetValue(dbColumnName, out var colSchema))
                {
                    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(jsonKey);
                    Insert(bytes, colSchema);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ToUpperAscii(byte b)
    {
        if (b >= 97 && b <= 122)
        {
            return (byte)(b - 32);
        }
        return b;
    }

    private void Insert(ReadOnlySpan<byte> columnName, ColumnSchema schema)
    {
        TrieNode current = _root;
        foreach (byte b in columnName)
        {
            byte upper = ToUpperAscii(b);
            var next = current.Children[upper];
            if (next == null)
            {
                next = new TrieNode();
                current.Children[upper] = next;
            }
            current = next;
        }
        current.Schema = schema;
    }

    public bool TryMatchColumn(ReadOnlySpan<byte> columnNameSpan, out ColumnSchema schema)
    {
        TrieNode current = _root;
        foreach (byte b in columnNameSpan)
        {
            byte upper = ToUpperAscii(b);
            var next = current.Children[upper];
            if (next == null)
            {
                schema = null!;
                return false;
            }
            current = next;
        }
        schema = current.Schema!;
        return schema != null;
    }

    public static bool IsValidFormat(ColumnSchema schema, ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return schema.IsNullable;
        }

        switch (schema.DataTypeLower)
        {
            case "int":
            case "integer":
            case "int4":
                if (reader.TokenType == JsonTokenType.Number)
                {
                    return reader.TryGetInt32(out _);
                }
                if (reader.TokenType == JsonTokenType.String)
                {
                    var numSpan = reader.ValueSpan;
                    return System.Buffers.Text.Utf8Parser.TryParse(numSpan, out int _, out int bytesConsumed) && bytesConsumed == numSpan.Length;
                }
                return false;

            case "smallint":
            case "int2":
                if (reader.TokenType == JsonTokenType.Number)
                {
                    return reader.TryGetInt16(out _);
                }
                if (reader.TokenType == JsonTokenType.String)
                {
                    var numSpan = reader.ValueSpan;
                    return System.Buffers.Text.Utf8Parser.TryParse(numSpan, out short _, out int bytesConsumed) && bytesConsumed == numSpan.Length;
                }
                return false;

            case "tinyint":
                if (reader.TokenType == JsonTokenType.Number)
                {
                    return reader.TryGetByte(out _);
                }
                if (reader.TokenType == JsonTokenType.True || reader.TokenType == JsonTokenType.False)
                {
                    return true;
                }
                if (reader.TokenType == JsonTokenType.String)
                {
                    var numSpan = reader.ValueSpan;
                    return System.Buffers.Text.Utf8Parser.TryParse(numSpan, out byte _, out int bytesConsumed) && bytesConsumed == numSpan.Length;
                }
                return false;

            case "bigint":
            case "int8":
                if (reader.TokenType == JsonTokenType.Number)
                {
                    return reader.TryGetInt64(out _);
                }
                if (reader.TokenType == JsonTokenType.String)
                {
                    var numSpan = reader.ValueSpan;
                    return System.Buffers.Text.Utf8Parser.TryParse(numSpan, out long _, out int bytesConsumed) && bytesConsumed == numSpan.Length;
                }
                return false;

            case "uuid":
            case "uniqueidentifier":
            case "guid":
                if (reader.TokenType == JsonTokenType.String)
                {
                    return reader.TryGetGuid(out _);
                }
                return System.Buffers.Text.Utf8Parser.TryParse(reader.ValueSpan, out Guid _, out _);

            case "varchar":
            case "nvarchar":
            case "char":
            case "nchar":
            case "character":
            case "bpchar":
            case "text":
            case "character varying":
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray or JsonTokenType.EndObject or JsonTokenType.EndArray)
                {
                    return false;
                }
                if (schema.MaxLength <= 0) return true;
                if (reader.TokenType == JsonTokenType.String && (reader.HasValueSequence || reader.ValueSpan.IndexOf((byte)'\\') >= 0))
                {
                    int maxBytes = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
                    byte[]? rented = null;
                    Span<byte> unescapedBuf = maxBytes <= 1024
                        ? stackalloc byte[1024]
                        : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes));
                    try
                    {
                        int written = reader.CopyString(unescapedBuf);
                        int unescapedChars = System.Text.Encoding.UTF8.GetCharCount(unescapedBuf[..written]);
                        return unescapedChars <= schema.MaxLength;
                    }
                    finally
                    {
                        if (rented != null)
                        {
                            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                        }
                    }
                }
                int charCount = System.Text.Encoding.UTF8.GetCharCount(reader.ValueSpan);
                return charCount <= schema.MaxLength;

            case "datetime":
            case "datetime2":
            case "timestamp":
            case "timestamp without time zone":
            case "timestamp with time zone":
            case "timestamptz":
            case "date":
                if (reader.TokenType == JsonTokenType.String || reader.TokenType == JsonTokenType.PropertyName)
                {
                    return reader.TryGetDateTime(out _);
                }
                return System.Buffers.Text.Utf8Parser.TryParse(reader.ValueSpan, out DateTime _, out _, 'O') ||
                       System.Buffers.Text.Utf8Parser.TryParse(reader.ValueSpan, out DateTime _, out _);

            case "json":
            case "jsonb":
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    var subReader = reader;
                    return subReader.TrySkip();
                }
                return true;

            case "boolean":
            case "bool":
            case "bit":
                if (reader.TokenType == JsonTokenType.True || reader.TokenType == JsonTokenType.False)
                {
                    return true;
                }
                var span = reader.ValueSpan;
                if (span.SequenceEqual("true"u8) || span.SequenceEqual("1"u8)) return true;
                if (span.SequenceEqual("false"u8) || span.SequenceEqual("0"u8)) return true;
                return System.Buffers.Text.Utf8Parser.TryParse(span, out bool _, out int boolConsumed) && boolConsumed == span.Length;

            case "real":
            case "float4":
                if (reader.TokenType == JsonTokenType.Number)
                {
                    return reader.TryGetSingle(out _);
                }
                if (reader.TokenType == JsonTokenType.String)
                {
                    var numSpan = reader.ValueSpan;
                    return System.Buffers.Text.Utf8Parser.TryParse(numSpan, out float _, out int bytesConsumed) && bytesConsumed == numSpan.Length;
                }
                return false;

            case "float":
            case "double precision":
            case "float8":
                if (reader.TokenType == JsonTokenType.Number)
                {
                    return reader.TryGetDouble(out _);
                }
                if (reader.TokenType == JsonTokenType.String)
                {
                    var numSpan = reader.ValueSpan;
                    return System.Buffers.Text.Utf8Parser.TryParse(numSpan, out double _, out int bytesConsumed) && bytesConsumed == numSpan.Length;
                }
                return false;

            case "decimal":
            case "numeric":
                if (reader.TokenType == JsonTokenType.Number)
                {
                    return reader.TryGetDecimal(out _);
                }
                if (reader.TokenType == JsonTokenType.String)
                {
                    var numSpan = reader.ValueSpan;
                    return System.Buffers.Text.Utf8Parser.TryParse(numSpan, out decimal _, out int bytesConsumed) && bytesConsumed == numSpan.Length;
                }
                return false;

            default:
                return true;
        }
    }

    private class TrieNode
    {
        public readonly TrieNode?[] Children = new TrieNode?[256];
        public ColumnSchema? Schema;
    }
}
