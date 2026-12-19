using System;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Glacier.Forge;

public sealed class SqlServerSink : IRelationalSink
{
    private SqlConnection? _connection;
    private ColumnSchema[] _schema = null!;
    private string _targetTable = null!;
    private PooledBatchDataReader _dataReader = null!;
    
    private const int MaxBatchSize = 10000;
    private int _currentRecordIndex = 0;
    private bool _isRecordActive = false;

    private enum FieldLiteralKind : byte
    {
        None = 0,
        LineSlice = 1,
        ScratchSlice = 2,
        True = 3,
        False = 4,
        Null = 5
    }

    // Reusable per-record scratch buffer for unescaped strings / non-line spans (zero steady-state GC allocs)
    private byte[] _recordScratch = null!;
    private int _recordScratchOffset = 0;

    // Per-record field buffering offsets to handle out-of-order and missing JSON fields
    private int[] _fieldOffsets = null!;
    private int[] _fieldLengths = null!;
    private bool[] _fieldPresent = null!;
    private bool[] _fieldPreserveLiterals = null!;
    private FieldLiteralKind[] _fieldKinds = null!;

    internal PooledBatchDataReader DataReader => _dataReader;
    internal int BufferedRecordCount => _currentRecordIndex;

    internal void InitializeBuffersForTesting(ColumnSchema[] schema)
    {
        _schema = schema;
        _targetTable = "dbo.TestTable";
        _dataReader = new PooledBatchDataReader(schema, MaxBatchSize);
        _fieldOffsets = new int[schema.Length];
        _fieldLengths = new int[schema.Length];
        _fieldPresent = new bool[schema.Length];
        _fieldPreserveLiterals = new bool[schema.Length];
        _fieldKinds = new FieldLiteralKind[schema.Length];
        _recordScratch = new byte[4096];
        _recordScratchOffset = 0;
    }

    public async Task InitializeAsync(string connectionString, string targetTable, ColumnSchema[] schema)
    {
        _schema = schema;
        _targetTable = targetTable;
        _dataReader = new PooledBatchDataReader(schema, MaxBatchSize);
        
        _fieldOffsets = new int[schema.Length];
        _fieldLengths = new int[schema.Length];
        _fieldPresent = new bool[schema.Length];
        _fieldPreserveLiterals = new bool[schema.Length];
        _fieldKinds = new FieldLiteralKind[schema.Length];
        _recordScratch = new byte[4096];
        _recordScratchOffset = 0;

        _connection = new SqlConnection(connectionString);
        await _connection.OpenAsync();
    }

    public void StartRecord()
    {
        Array.Clear(_fieldPresent, 0, _fieldPresent.Length);
        Array.Clear(_fieldPreserveLiterals, 0, _fieldPreserveLiterals.Length);
        Array.Clear(_fieldKinds, 0, _fieldKinds.Length);
        _recordScratchOffset = 0;
        _isRecordActive = true;
    }

    public void WriteField(int colIndex, ReadOnlySpan<byte> value, ReadOnlySpan<byte> line, FieldValueKind kind = FieldValueKind.Auto)
    {
        if (!_isRecordActive)
            throw new InvalidOperationException("No active record. Call StartRecord first.");

        if (kind == FieldValueKind.Null)
        {
            _fieldKinds[colIndex] = FieldLiteralKind.Null;
            _fieldPresent[colIndex] = true;
            return;
        }

        if (kind == FieldValueKind.BooleanTrue)
        {
            _fieldKinds[colIndex] = FieldLiteralKind.True;
            _fieldPresent[colIndex] = true;
            return;
        }

        if (kind == FieldValueKind.BooleanFalse)
        {
            _fieldKinds[colIndex] = FieldLiteralKind.False;
            _fieldPresent[colIndex] = true;
            return;
        }

        if (kind == FieldValueKind.Auto)
        {
            if (value.SequenceEqual("true"u8))
            {
                _fieldKinds[colIndex] = FieldLiteralKind.True;
                _fieldPresent[colIndex] = true;
                return;
            }

            if (value.SequenceEqual("false"u8))
            {
                _fieldKinds[colIndex] = FieldLiteralKind.False;
                _fieldPresent[colIndex] = true;
                return;
            }

            if (value.IsEmpty || value.SequenceEqual("null"u8))
            {
                _fieldKinds[colIndex] = FieldLiteralKind.Null;
                _fieldPresent[colIndex] = true;
                return;
            }
        }

        _fieldPreserveLiterals[colIndex] = kind is FieldValueKind.ScalarOrString or FieldValueKind.RawJson;

        if (value.IsEmpty)
        {
            _fieldOffsets[colIndex] = 0;
            _fieldLengths[colIndex] = 0;
            _fieldKinds[colIndex] = FieldLiteralKind.ScratchSlice;
            _fieldPresent[colIndex] = true;
            return;
        }

        unsafe
        {
            fixed (byte* pLine = line)
            fixed (byte* pVal = value)
            {
                long diff = pVal - pLine;
                if (pLine != null && diff >= 0 && diff + value.Length <= line.Length)
                {
                    _fieldOffsets[colIndex] = (int)diff;
                    _fieldLengths[colIndex] = value.Length;
                    _fieldKinds[colIndex] = FieldLiteralKind.LineSlice;
                    _fieldPresent[colIndex] = true;
                }
                else
                {
                    int start = AppendToRecordScratch(value);
                    _fieldOffsets[colIndex] = start;
                    _fieldLengths[colIndex] = value.Length;
                    _fieldKinds[colIndex] = FieldLiteralKind.ScratchSlice;
                    _fieldPresent[colIndex] = true;
                }
            }
        }
    }

    private int AppendToRecordScratch(ReadOnlySpan<byte> value)
    {
        if (value.Length > _recordScratch.Length - _recordScratchOffset)
        {
            int needed = checked(_recordScratchOffset + value.Length + 1024);
            int doubled = _recordScratch.Length <= int.MaxValue / 2 ? _recordScratch.Length * 2 : int.MaxValue;
            int newCap = Math.Max(doubled, needed);
            byte[] grown = new byte[newCap];
            Buffer.BlockCopy(_recordScratch, 0, grown, 0, _recordScratchOffset);
            _recordScratch = grown;
        }

        int offset = _recordScratchOffset;
        value.CopyTo(_recordScratch.AsSpan(offset, value.Length));
        _recordScratchOffset += value.Length;
        return offset;
    }

    public void EndRecord(bool commit, ReadOnlySpan<byte> line)
    {
        if (!_isRecordActive)
            throw new InvalidOperationException("No active record to end.");

        _isRecordActive = false;

        if (!commit)
            return;

        // Process buffered fields for the current row in schema order
        for (int i = 0; i < _schema.Length; i++)
        {
            if (!_fieldPresent[i] || _fieldKinds[i] == FieldLiteralKind.Null)
            {
                _dataReader.SetNull(i, _currentRecordIndex);
                continue;
            }

            string type = _schema[i].DataTypeLower;

            if (_fieldKinds[i] == FieldLiteralKind.True)
            {
                if (type is "boolean" or "bool" or "bit")
                    _dataReader.SetValue(i, _currentRecordIndex, true);
                else if (type is "smallint" or "int2")
                    _dataReader.SetValue(i, _currentRecordIndex, (short)1);
                else if (type is "tinyint")
                    _dataReader.SetValue(i, _currentRecordIndex, (byte)1);
                else if (type is "int" or "integer" or "int4")
                    _dataReader.SetValue(i, _currentRecordIndex, 1);
                else if (type is "bigint" or "int8")
                    _dataReader.SetValue(i, _currentRecordIndex, 1L);
                else if (IsStringColumnType(type))
                    _dataReader.SetString(i, _currentRecordIndex, "true"u8);
                else
                    _dataReader.SetNull(i, _currentRecordIndex);
                continue;
            }

            if (_fieldKinds[i] == FieldLiteralKind.False)
            {
                if (type is "boolean" or "bool" or "bit")
                    _dataReader.SetValue(i, _currentRecordIndex, false);
                else if (type is "smallint" or "int2")
                    _dataReader.SetValue(i, _currentRecordIndex, (short)0);
                else if (type is "tinyint")
                    _dataReader.SetValue(i, _currentRecordIndex, (byte)0);
                else if (type is "int" or "integer" or "int4")
                    _dataReader.SetValue(i, _currentRecordIndex, 0);
                else if (type is "bigint" or "int8")
                    _dataReader.SetValue(i, _currentRecordIndex, 0L);
                else if (IsStringColumnType(type))
                    _dataReader.SetString(i, _currentRecordIndex, "false"u8);
                else
                    _dataReader.SetNull(i, _currentRecordIndex);
                continue;
            }

            ReadOnlySpan<byte> valSpan;
            if (_fieldKinds[i] == FieldLiteralKind.LineSlice)
            {
                if (_fieldOffsets[i] < 0 || _fieldOffsets[i] + _fieldLengths[i] > line.Length)
                {
                    _dataReader.SetNull(i, _currentRecordIndex);
                    continue;
                }
                valSpan = line.Slice(_fieldOffsets[i], _fieldLengths[i]);
            }
            else if (_fieldKinds[i] == FieldLiteralKind.ScratchSlice)
            {
                valSpan = _recordScratch.AsSpan(_fieldOffsets[i], _fieldLengths[i]);
            }
            else
            {
                _dataReader.SetNull(i, _currentRecordIndex);
                continue;
            }

            if (!_fieldPreserveLiterals[i] && (valSpan.IsEmpty || valSpan.SequenceEqual("null"u8)))
            {
                _dataReader.SetNull(i, _currentRecordIndex);
                continue;
            }

            switch (type)
            {
                case "int":
                case "integer":
                case "int4":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out int intVal, out int intConsumed) && intConsumed == valSpan.Length)
                        _dataReader.SetValue(i, _currentRecordIndex, intVal);
                    else
                        _dataReader.SetNull(i, _currentRecordIndex);
                    break;

                case "smallint":
                case "int2":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out short shortVal, out int shortConsumed) && shortConsumed == valSpan.Length)
                        _dataReader.SetValue(i, _currentRecordIndex, shortVal);
                    else
                        _dataReader.SetNull(i, _currentRecordIndex);
                    break;

                case "tinyint":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out byte byteVal, out int byteConsumed) && byteConsumed == valSpan.Length)
                        _dataReader.SetValue(i, _currentRecordIndex, byteVal);
                    else
                        _dataReader.SetNull(i, _currentRecordIndex);
                    break;

                case "bigint":
                case "int8":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out long longVal, out int longConsumed) && longConsumed == valSpan.Length)
                        _dataReader.SetValue(i, _currentRecordIndex, longVal);
                    else
                        _dataReader.SetNull(i, _currentRecordIndex);
                    break;

                case "uniqueidentifier":
                case "guid":
                case "uuid":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out Guid guidVal, out int guidConsumed) && guidConsumed == valSpan.Length)
                        _dataReader.SetValue(i, _currentRecordIndex, guidVal);
                    else
                        _dataReader.SetNull(i, _currentRecordIndex);
                    break;

                case "boolean":
                case "bool":
                case "bit":
                    if (valSpan.SequenceEqual("true"u8) || valSpan.SequenceEqual("1"u8))
                    {
                        _dataReader.SetValue(i, _currentRecordIndex, true);
                    }
                    else if (valSpan.SequenceEqual("false"u8) || valSpan.SequenceEqual("0"u8))
                    {
                        _dataReader.SetValue(i, _currentRecordIndex, false);
                    }
                    else if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out bool boolVal, out int boolConsumed) && boolConsumed == valSpan.Length)
                    {
                        _dataReader.SetValue(i, _currentRecordIndex, boolVal);
                    }
                    else
                    {
                        _dataReader.SetNull(i, _currentRecordIndex);
                    }
                    break;

                case "datetime":
                case "datetime2":
                case "timestamp":
                case "timestamp without time zone":
                case "timestamp with time zone":
                case "timestamptz":
                case "date":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out DateTime dtVal, out int dtConsumed, 'O') && dtConsumed == valSpan.Length)
                    {
                        _dataReader.SetValue(i, _currentRecordIndex, dtVal);
                    }
                    else if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out DateTime dtVal2, out int dtConsumed2) && dtConsumed2 == valSpan.Length)
                    {
                        _dataReader.SetValue(i, _currentRecordIndex, dtVal2);
                    }
                    else
                    {
                        try
                        {
                            string dateStr = System.Text.Encoding.UTF8.GetString(valSpan);
                            if (DateTime.TryParse(dateStr, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dtFallback))
                                _dataReader.SetValue(i, _currentRecordIndex, dtFallback);
                            else
                                _dataReader.SetNull(i, _currentRecordIndex);
                        }
                        catch
                        {
                            _dataReader.SetNull(i, _currentRecordIndex);
                        }
                    }
                    break;

                case "real":
                case "float4":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out float fltVal, out int fltConsumed) && fltConsumed == valSpan.Length)
                        _dataReader.SetValue(i, _currentRecordIndex, fltVal);
                    else
                        _dataReader.SetNull(i, _currentRecordIndex);
                    break;

                case "float":
                case "double precision":
                case "float8":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out double dblVal, out int dblConsumed) && dblConsumed == valSpan.Length)
                        _dataReader.SetValue(i, _currentRecordIndex, dblVal);
                    else
                        _dataReader.SetNull(i, _currentRecordIndex);
                    break;

                case "decimal":
                case "numeric":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out decimal decVal, out int decConsumed) && decConsumed == valSpan.Length)
                        _dataReader.SetValue(i, _currentRecordIndex, decVal);
                    else
                        _dataReader.SetNull(i, _currentRecordIndex);
                    break;

                default: // varchar, nvarchar, text, json, jsonb
                    _dataReader.SetString(i, _currentRecordIndex, valSpan);
                    break;
            }
        }

        _currentRecordIndex++;
    }

    public async Task FlushBatchAsync()
    {
        if (_currentRecordIndex == 0)
            return;

        if (_connection == null)
            throw new InvalidOperationException("Sink is not initialized.");

        _dataReader.Reset(_currentRecordIndex);

        using SqlBulkCopy bulkCopy = new(_connection);
        bulkCopy.DestinationTableName = QuoteSqlServerTableName(_targetTable);
            bulkCopy.BatchSize = _currentRecordIndex;
            
            // Map columns
            for (int i = 0; i < _schema.Length; i++)
            {
                bulkCopy.ColumnMappings.Add(i, _schema[i].ColumnName);
            }

            await bulkCopy.WriteToServerAsync(_dataReader);

        _dataReader.ClearBatch();
        _currentRecordIndex = 0;
    }

    internal static string QuoteSqlServerTableName(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName) || tableName.IndexOf('\0') >= 0)
            throw new ArgumentException("Table name cannot be null, whitespace, or contain NUL bytes.", nameof(tableName));

        string[] parts = tableName.Split('.');
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i].Trim();
            if (part.Length >= 2 && part[0] == '[' && part[^1] == ']')
            {
                part = part[1..^1];
            }
            if (part.Length == 0)
                throw new ArgumentException("Table name segment cannot be empty.", nameof(tableName));

            parts[i] = $"[{part.Replace("]", "]]")}]";
        }
        return string.Join('.', parts);
    }

    private static bool IsStringColumnType(string type) =>
        type is not ("int" or "integer" or "int4" or "smallint" or "int2" or "tinyint"
            or "bigint" or "int8" or "uuid" or "uniqueidentifier" or "guid"
            or "boolean" or "bool" or "bit"
            or "datetime" or "datetime2" or "timestamp" or "timestamp without time zone"
            or "timestamp with time zone" or "timestamptz" or "date"
            or "real" or "float4" or "float" or "double precision" or "float8"
            or "decimal" or "numeric");

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_currentRecordIndex > 0)
            {
                await FlushBatchAsync();
            }
        }
        finally
        {
            if (_connection != null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }
        }
    }
}

public sealed class PooledBatchDataReader : DbDataReader
{
    private readonly ColumnSchema[] _schema;
    private int _rowCount;
    private int _currentRow = -1;

    private readonly Array[] _columnBuffers;
    private readonly bool[][] _nullIndicators;

    private char[] _stringBuffer;
    private int _stringBufferOffset;
    private readonly int[][] _stringOffsets;
    private readonly int[][] _stringLengths;

    // Zero-allocation cached SqlChars wrappers per column
    private readonly System.Data.SqlTypes.SqlChars[] _sqlCharsWrappers;

    public PooledBatchDataReader(ColumnSchema[] schema, int maxBatchSize)
    {
        _schema = schema;
        _columnBuffers = new Array[schema.Length];
        _nullIndicators = new bool[schema.Length][];
        _stringOffsets = new int[schema.Length][];
        _stringLengths = new int[schema.Length][];
        _sqlCharsWrappers = new System.Data.SqlTypes.SqlChars[schema.Length];

        // Size the string buffer generously (e.g. 10,000 rows * 512 chars/row average)
        _stringBuffer = new char[maxBatchSize * 512];

        for (int i = 0; i < schema.Length; i++)
        {
            _nullIndicators[i] = new bool[maxBatchSize];
            string type = schema[i].DataTypeLower;
            
            _columnBuffers[i] = type switch
            {
                "int" or "integer" or "int4" => new int[maxBatchSize],
                "smallint" or "int2" => new short[maxBatchSize],
                "tinyint" => new byte[maxBatchSize],
                "bigint" or "int8" => new long[maxBatchSize],
                "uniqueidentifier" or "guid" or "uuid" => new Guid[maxBatchSize],
                "boolean" or "bool" or "bit" => new bool[maxBatchSize],
                "datetime" or "datetime2" or "timestamp" or "timestamp without time zone" or "timestamp with time zone" or "timestamptz" or "date" => new DateTime[maxBatchSize],
                "real" or "float4" => new float[maxBatchSize],
                "float" or "double precision" or "float8" => new double[maxBatchSize],
                "decimal" or "numeric" => new decimal[maxBatchSize],
                _ => Array.Empty<string>() // empty placeholder for string types
            };

            if (_columnBuffers[i].Length == 0)
            {
                _stringOffsets[i] = new int[maxBatchSize];
                _stringLengths[i] = new int[maxBatchSize];

                // Pre-allocate SqlChars with a sensible initial size.
                int initialBufSize = schema[i].MaxLength > 0 ? schema[i].MaxLength : 2048;
                _sqlCharsWrappers[i] = new System.Data.SqlTypes.SqlChars(new char[initialBufSize]);
            }
        }
    }

    public void Reset(int rowCount)
    {
        _rowCount = rowCount;
        _currentRow = -1;
    }

    public void ClearBatch()
    {
        _rowCount = 0;
        _currentRow = -1;
        _stringBufferOffset = 0;
    }

    public void SetNull(int colIndex, int rowIndex)
    {
        _nullIndicators[colIndex][rowIndex] = true;
    }

    public void SetValue<T>(int colIndex, int rowIndex, T value) where T : struct
    {
        _nullIndicators[colIndex][rowIndex] = false;
        ((T[])_columnBuffers[colIndex])[rowIndex] = value;
    }

    public void SetString(int colIndex, int rowIndex, ReadOnlySpan<byte> value)
    {
        _nullIndicators[colIndex][rowIndex] = false;

        int charCount = System.Text.Encoding.UTF8.GetCharCount(value);
        if (_stringBufferOffset + charCount > _stringBuffer.Length)
        {
            int newCapacity = Math.Max(_stringBuffer.Length * 2, _stringBufferOffset + charCount + 8192);
            char[] newBuf = new char[newCapacity];
            Array.Copy(_stringBuffer, 0, newBuf, 0, _stringBufferOffset);
            _stringBuffer = newBuf;
        }

        int written = System.Text.Encoding.UTF8.GetChars(value, _stringBuffer.AsSpan(_stringBufferOffset));
        _stringOffsets[colIndex][rowIndex] = _stringBufferOffset;
        _stringLengths[colIndex][rowIndex] = written;
        _stringBufferOffset += written;
    }

    // DbDataReader Implementation:
    public override bool Read()
    {
        _currentRow++;
        return _currentRow < _rowCount;
    }

    public override bool IsDBNull(int ordinal) => _nullIndicators[ordinal][_currentRow];

    public override int GetInt32(int ordinal) => ((int[])_columnBuffers[ordinal])[_currentRow];
    public override short GetInt16(int ordinal) => ((short[])_columnBuffers[ordinal])[_currentRow];
    public override long GetInt64(int ordinal) => ((long[])_columnBuffers[ordinal])[_currentRow];
    public override Guid GetGuid(int ordinal) => ((Guid[])_columnBuffers[ordinal])[_currentRow];
    public override bool GetBoolean(int ordinal) => ((bool[])_columnBuffers[ordinal])[_currentRow];
    public override DateTime GetDateTime(int ordinal) => ((DateTime[])_columnBuffers[ordinal])[_currentRow];
    public override double GetDouble(int ordinal) => ((double[])_columnBuffers[ordinal])[_currentRow];
    public override decimal GetDecimal(int ordinal) => ((decimal[])_columnBuffers[ordinal])[_currentRow];

    public override string GetString(int ordinal)
    {
        int offset = _stringOffsets[ordinal][_currentRow];
        int length = _stringLengths[ordinal][_currentRow];
        return new string(_stringBuffer, offset, length);
    }

    public override object GetValue(int ordinal)
    {
        if (IsDBNull(ordinal)) 
            return DBNull.Value;

        string type = _schema[ordinal].DataTypeLower;
        return type switch
        {
            "int" or "integer" or "int4" => GetInt32(ordinal),
            "smallint" or "int2" => GetInt16(ordinal),
            "tinyint" => GetByte(ordinal),
            "bigint" or "int8" => GetInt64(ordinal),
            "uniqueidentifier" or "guid" or "uuid" => GetGuid(ordinal),
            "boolean" or "bool" or "bit" => GetBoolean(ordinal),
            "datetime" or "datetime2" or "timestamp" or "timestamp without time zone" or "timestamp with time zone" or "timestamptz" or "date" => GetDateTime(ordinal),
            "real" or "float4" => GetFloat(ordinal),
            "float" or "double precision" or "float8" => GetDouble(ordinal),
            "decimal" or "numeric" => GetDecimal(ordinal),
            _ => GetSqlChars(ordinal) // Return reusable SqlChars wrapper to avoid string allocations
        };
    }

    private System.Data.SqlTypes.SqlChars GetSqlChars(int ordinal)
    {
        int offset = _stringOffsets[ordinal][_currentRow];
        int length = _stringLengths[ordinal][_currentRow];
        
        var wrapper = _sqlCharsWrappers[ordinal];
        
        if (wrapper.MaxLength < length)
        {
            wrapper = new System.Data.SqlTypes.SqlChars(new char[length * 2]);
            _sqlCharsWrappers[ordinal] = wrapper;
        }

        wrapper.Write(0, _stringBuffer, offset, length);
        wrapper.SetLength(length);

        return wrapper;
    }

    public override int FieldCount => _schema.Length;
    public override int Depth => 0;
    public override bool IsClosed => false;
    public override int RecordsAffected => -1;
    public override bool HasRows => _rowCount > 0;

    public override string GetName(int ordinal) => _schema[ordinal].ColumnName;
    public override int GetOrdinal(string name)
    {
        for (int i = 0; i < _schema.Length; i++)
        {
            if (_schema[i].ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    public override string GetDataTypeName(int ordinal) => _schema[ordinal].DataType;

    [return: System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicFields | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetFieldType(int ordinal)
    {
        string type = _schema[ordinal].DataTypeLower;
        return type switch
        {
            "int" or "integer" or "int4" => typeof(int),
            "smallint" or "int2" => typeof(short),
            "tinyint" => typeof(byte),
            "bigint" or "int8" => typeof(long),
            "uniqueidentifier" or "guid" or "uuid" => typeof(Guid),
            "boolean" or "bool" or "bit" => typeof(bool),
            "datetime" or "datetime2" or "timestamp" or "timestamp without time zone" or "timestamp with time zone" or "timestamptz" or "date" => typeof(DateTime),
            "real" or "float4" => typeof(float),
            "float" or "double precision" or "float8" => typeof(double),
            "decimal" or "numeric" => typeof(decimal),
            _ => typeof(System.Data.SqlTypes.SqlChars)
        };
    }

    public override int GetValues(object[] values)
    {
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }
        return count;
    }

    public override IEnumerator GetEnumerator() => throw new NotSupportedException();

    // Required Abstract Overrides from DbDataReader / IDataRecord:
    public override object this[int ordinal] => GetValue(ordinal);
    public override object this[string name] => GetValue(GetOrdinal(name));

    public override bool NextResult() => false;
    public override void Close() { }

    public override byte GetByte(int ordinal) => ((byte[])_columnBuffers[ordinal])[_currentRow];
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public override char GetChar(int ordinal) => throw new NotSupportedException();
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public override float GetFloat(int ordinal) => ((float[])_columnBuffers[ordinal])[_currentRow];
}
