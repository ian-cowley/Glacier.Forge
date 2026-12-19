using System;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace Glacier.Forge;

public sealed class PostgresSink : IRelationalSink
{
    private string _connectionString = null!;
    private NpgsqlConnection? _connection;
    private ColumnSchema[] _schema = null!;
    private string _targetTable = null!;
    private string _copySql = null!;
    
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

    // Local in-memory batch buffers to prevent holding connection/transactions open during slow ingestion
    private Array[] _columnBuffers = null!;
    private bool[][] _nullIndicators = null!;

    // Buffer for all string characters (stored as raw UTF-8 bytes) in the current batch
    private byte[] _stringBuffer = null!;
    private int _stringBufferOffset = 0;
    private int[][] _stringOffsets = null!;
    private int[][] _stringLengths = null!;

    // Reusable per-record scratch buffer for unescaped strings / non-line spans (zero steady-state GC allocs)
    private byte[] _recordScratch = null!;
    private int _recordScratchOffset = 0;

    // Per-record field buffering offsets to handle out-of-order and missing JSON fields
    private int[] _fieldOffsets = null!;
    private int[] _fieldLengths = null!;
    private bool[] _fieldPresent = null!;
    private bool[] _fieldPreserveLiterals = null!;
    private FieldLiteralKind[] _fieldKinds = null!;

    public Task InitializeAsync(string connectionString, string targetTable, ColumnSchema[] schema)
    {
        _connectionString = connectionString;
        _schema = schema;
        _targetTable = targetTable;

        _fieldOffsets = new int[schema.Length];
        _fieldLengths = new int[schema.Length];
        _fieldPresent = new bool[schema.Length];
        _fieldPreserveLiterals = new bool[schema.Length];
        _fieldKinds = new FieldLiteralKind[schema.Length];
        _recordScratch = new byte[4096];
        _recordScratchOffset = 0;

        _columnBuffers = new Array[schema.Length];
        _nullIndicators = new bool[schema.Length][];
        _stringOffsets = new int[schema.Length][];
        _stringLengths = new int[schema.Length][];

        // 10,000 records * 512 bytes average size
        _stringBuffer = new byte[MaxBatchSize * 512];

        for (int i = 0; i < schema.Length; i++)
        {
            _nullIndicators[i] = new bool[MaxBatchSize];
            string type = schema[i].DataTypeLower;
            
            _columnBuffers[i] = type switch
            {
                "int" or "integer" or "int4" => new int[MaxBatchSize],
                "smallint" or "int2" or "tinyint" => new short[MaxBatchSize],
                "bigint" or "int8" => new long[MaxBatchSize],
                "uuid" or "uniqueidentifier" or "guid" => new Guid[MaxBatchSize],
                "boolean" or "bool" or "bit" => new bool[MaxBatchSize],
                "datetime" or "datetime2" or "timestamp" or "timestamp without time zone" or "timestamp with time zone" or "timestamptz" or "date" => new DateTime[MaxBatchSize],
                "real" or "float4" => new float[MaxBatchSize],
                "float" or "double precision" or "float8" => new double[MaxBatchSize],
                "decimal" or "numeric" => new decimal[MaxBatchSize],
                _ => Array.Empty<byte>() // empty placeholder for strings
            };

            if (_columnBuffers[i].Length == 0)
            {
                _stringOffsets[i] = new int[MaxBatchSize];
                _stringLengths[i] = new int[MaxBatchSize];
            }
        }

        // Build COPY command: COPY schema.tableName (col1, col2, ...) FROM STDIN (FORMAT BINARY)
        var columnsBuilder = new System.Text.StringBuilder();
        for (int i = 0; i < schema.Length; i++)
        {
            if (i > 0) columnsBuilder.Append(", ");
            columnsBuilder.Append(QuoteIdentifier(schema[i].ColumnName));
        }

        string quotedTable = QuoteTableName(targetTable);
        _copySql = $"COPY {quotedTable} ({columnsBuilder}) FROM STDIN (FORMAT BINARY)";

        return Task.CompletedTask;
    }

    internal static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.IndexOf('\0') >= 0)
            throw new ArgumentException("SQL identifier cannot be null, whitespace, or contain NUL bytes.", nameof(identifier));

        string trimmed = identifier.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1];
        }
        if (trimmed.Length == 0)
            throw new ArgumentException("SQL identifier cannot be empty.", nameof(identifier));

        return $"\"{trimmed.Replace("\"", "\"\"")}\"";
    }

    internal static string QuoteTableName(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName) || tableName.IndexOf('\0') >= 0)
            throw new ArgumentException("Table name cannot be null, whitespace, or contain NUL bytes.", nameof(tableName));

        int dot = tableName.IndexOf('.');
        if (dot >= 0)
        {
            string schema = QuoteIdentifier(tableName[..dot]);
            string table = QuoteIdentifier(tableName[(dot + 1)..]);
            return $"{schema}.{table}";
        }
        return QuoteIdentifier(tableName);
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
                _nullIndicators[i][_currentRecordIndex] = true;
                continue;
            }

            string type = _schema[i].DataTypeLower;

            if (_fieldKinds[i] == FieldLiteralKind.True)
            {
                _nullIndicators[i][_currentRecordIndex] = false;
                if (type is "boolean" or "bool" or "bit")
                    ((bool[])_columnBuffers[i])[_currentRecordIndex] = true;
                else if (type is "int" or "integer" or "int4")
                    ((int[])_columnBuffers[i])[_currentRecordIndex] = 1;
                else if (type is "smallint" or "int2" or "tinyint")
                    ((short[])_columnBuffers[i])[_currentRecordIndex] = 1;
                else if (type is "bigint" or "int8")
                    ((long[])_columnBuffers[i])[_currentRecordIndex] = 1L;
                else if (_stringOffsets[i] != null)
                    AppendStringToBuffer(i, "true"u8);
                else
                    _nullIndicators[i][_currentRecordIndex] = true;
                continue;
            }

            if (_fieldKinds[i] == FieldLiteralKind.False)
            {
                _nullIndicators[i][_currentRecordIndex] = false;
                if (type is "boolean" or "bool" or "bit")
                    ((bool[])_columnBuffers[i])[_currentRecordIndex] = false;
                else if (type is "int" or "integer" or "int4")
                    ((int[])_columnBuffers[i])[_currentRecordIndex] = 0;
                else if (type is "smallint" or "int2" or "tinyint")
                    ((short[])_columnBuffers[i])[_currentRecordIndex] = 0;
                else if (type is "bigint" or "int8")
                    ((long[])_columnBuffers[i])[_currentRecordIndex] = 0L;
                else if (_stringOffsets[i] != null)
                    AppendStringToBuffer(i, "false"u8);
                else
                    _nullIndicators[i][_currentRecordIndex] = true;
                continue;
            }

            ReadOnlySpan<byte> valSpan;
            if (_fieldKinds[i] == FieldLiteralKind.LineSlice)
            {
                if (_fieldOffsets[i] < 0 || _fieldOffsets[i] + _fieldLengths[i] > line.Length)
                {
                    _nullIndicators[i][_currentRecordIndex] = true;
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
                _nullIndicators[i][_currentRecordIndex] = true;
                continue;
            }

            if (!_fieldPreserveLiterals[i] && (valSpan.IsEmpty || valSpan.SequenceEqual("null"u8)))
            {
                _nullIndicators[i][_currentRecordIndex] = true;
                continue;
            }

            _nullIndicators[i][_currentRecordIndex] = false;

            switch (type)
            {
                case "int":
                case "integer":
                case "int4":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out int intVal, out int intConsumed) && intConsumed == valSpan.Length)
                    {
                        ((int[])_columnBuffers[i])[_currentRecordIndex] = intVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                case "smallint":
                case "int2":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out short shortVal, out int shortConsumed) && shortConsumed == valSpan.Length)
                    {
                        ((short[])_columnBuffers[i])[_currentRecordIndex] = shortVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                case "tinyint":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out byte byteVal, out int byteConsumed) && byteConsumed == valSpan.Length)
                    {
                        ((short[])_columnBuffers[i])[_currentRecordIndex] = byteVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                case "bigint":
                case "int8":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out long longVal, out int longConsumed) && longConsumed == valSpan.Length)
                    {
                        ((long[])_columnBuffers[i])[_currentRecordIndex] = longVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                case "uuid":
                case "uniqueidentifier":
                case "guid":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out Guid guidVal, out int guidConsumed) && guidConsumed == valSpan.Length)
                    {
                        ((Guid[])_columnBuffers[i])[_currentRecordIndex] = guidVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                case "boolean":
                case "bool":
                case "bit":
                    if (valSpan.SequenceEqual("true"u8) || valSpan.SequenceEqual("1"u8))
                    {
                        ((bool[])_columnBuffers[i])[_currentRecordIndex] = true;
                    }
                    else if (valSpan.SequenceEqual("false"u8) || valSpan.SequenceEqual("0"u8))
                    {
                        ((bool[])_columnBuffers[i])[_currentRecordIndex] = false;
                    }
                    else if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out bool boolVal, out int boolConsumed) && boolConsumed == valSpan.Length)
                    {
                        ((bool[])_columnBuffers[i])[_currentRecordIndex] = boolVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                case "datetime":
                case "datetime2":
                case "timestamp":
                case "timestamp without time zone":
                case "timestamp with time zone":
                case "timestamptz":
                case "date":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out DateTime dtVal, out int dtConsumed, 'O') &&
                        dtConsumed == valSpan.Length)
                    {
                        ((DateTime[])_columnBuffers[i])[_currentRecordIndex] = NormalizePostgresDateTime(type, dtVal);
                    }
                    else if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out DateTime dtVal2, out int dtConsumed2) &&
                             dtConsumed2 == valSpan.Length)
                    {
                        ((DateTime[])_columnBuffers[i])[_currentRecordIndex] = NormalizePostgresDateTime(type, dtVal2);
                    }
                    else
                    {
                        try
                        {
                            string dateStr = System.Text.Encoding.UTF8.GetString(valSpan);
                            if (DateTime.TryParse(
                                    dateStr,
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    System.Globalization.DateTimeStyles.RoundtripKind,
                                    out DateTime dtFallback))
                            {
                                ((DateTime[])_columnBuffers[i])[_currentRecordIndex] = NormalizePostgresDateTime(type, dtFallback);
                            }
                            else
                            {
                                _nullIndicators[i][_currentRecordIndex] = true;
                            }
                        }
                        catch
                        {
                            _nullIndicators[i][_currentRecordIndex] = true;
                        }
                    }
                    break;

                case "real":
                case "float4":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out float fltVal, out int fltConsumed) && fltConsumed == valSpan.Length)
                    {
                        ((float[])_columnBuffers[i])[_currentRecordIndex] = fltVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                case "float":
                case "double precision":
                case "float8":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out double dblVal, out int dblConsumed) && dblConsumed == valSpan.Length)
                    {
                        ((double[])_columnBuffers[i])[_currentRecordIndex] = dblVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                case "decimal":
                case "numeric":
                    if (System.Buffers.Text.Utf8Parser.TryParse(valSpan, out decimal decVal, out int decConsumed) && decConsumed == valSpan.Length)
                    {
                        ((decimal[])_columnBuffers[i])[_currentRecordIndex] = decVal;
                    }
                    else
                    {
                        _nullIndicators[i][_currentRecordIndex] = true;
                    }
                    break;

                default: // varchar, nvarchar, text, character varying, json, jsonb
                    AppendStringToBuffer(i, valSpan);
                    break;
            }
        }

        _currentRecordIndex++;
    }

    private void AppendStringToBuffer(int colIndex, ReadOnlySpan<byte> valSpan)
    {
        if (_stringBufferOffset + valSpan.Length > _stringBuffer.Length)
        {
            int newCapacity = Math.Max(_stringBuffer.Length * 2, _stringBufferOffset + valSpan.Length + 8192);
            byte[] newBuf = new byte[newCapacity];
            Buffer.BlockCopy(_stringBuffer, 0, newBuf, 0, _stringBufferOffset);
            _stringBuffer = newBuf;
        }

        valSpan.CopyTo(_stringBuffer.AsSpan(_stringBufferOffset));
        _stringOffsets[colIndex][_currentRecordIndex] = _stringBufferOffset;
        _stringLengths[colIndex][_currentRecordIndex] = valSpan.Length;
        _stringBufferOffset += valSpan.Length;
    }

    private async Task<NpgsqlConnection> EnsureOpenConnectionAsync()
    {
        if (_connection == null)
        {
            _connection = new NpgsqlConnection(_connectionString);
            await _connection.OpenAsync();
        }
        else if (_connection.State != System.Data.ConnectionState.Open)
        {
            await _connection.DisposeAsync();
            _connection = new NpgsqlConnection(_connectionString);
            await _connection.OpenAsync();
        }

        return _connection;
    }

    public async Task FlushBatchAsync()
    {
        if (_currentRecordIndex == 0)
            return;

        NpgsqlConnection connection = await EnsureOpenConnectionAsync();

        try
        {
            using (var importer = await connection.BeginBinaryImportAsync(_copySql))
            {
                for (int rowIndex = 0; rowIndex < _currentRecordIndex; rowIndex++)
                {
                    importer.StartRow();

                    for (int colIndex = 0; colIndex < _schema.Length; colIndex++)
                    {
                        if (_nullIndicators[colIndex][rowIndex])
                        {
                            importer.WriteNull();
                            continue;
                        }

                        string type = _schema[colIndex].DataTypeLower;
                        NpgsqlDbType npgsqlType = MapToNpgsqlDbType(type);

                        switch (type)
                        {
                            case "int":
                            case "integer":
                            case "int4":
                                importer.Write(((int[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            case "smallint":
                            case "int2":
                            case "tinyint":
                                importer.Write(((short[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            case "bigint":
                            case "int8":
                                importer.Write(((long[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            case "uuid":
                            case "uniqueidentifier":
                            case "guid":
                                importer.Write(((Guid[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            case "boolean":
                            case "bool":
                            case "bit":
                                importer.Write(((bool[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            case "datetime":
                            case "datetime2":
                            case "timestamp":
                            case "timestamp without time zone":
                            case "timestamp with time zone":
                            case "timestamptz":
                            case "date":
                                importer.Write(((DateTime[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            case "real":
                            case "float4":
                                importer.Write(((float[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            case "float":
                            case "double precision":
                            case "float8":
                                importer.Write(((double[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            case "decimal":
                            case "numeric":
                                importer.Write(((decimal[])_columnBuffers[colIndex])[rowIndex], npgsqlType);
                                break;

                            default: // varchar, nvarchar, text, character varying
                                int offset = _stringOffsets[colIndex][rowIndex];
                                int length = _stringLengths[colIndex][rowIndex];
                                // Write directly as ReadOnlyMemory<byte> containing raw UTF-8 bytes
                                importer.Write(_stringBuffer.AsMemory(offset, length), npgsqlType);
                                break;
                        }
                    }
                }

                await importer.CompleteAsync();
            }
        }
        catch
        {
            if (_connection != null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }
            throw;
        }

        // Reset buffer cursors
        _currentRecordIndex = 0;
        _stringBufferOffset = 0;
    }

    internal static DateTime NormalizePostgresDateTime(string type, DateTime dt)
    {
        if (type is "timestamp with time zone" or "timestamptz")
        {
            return dt.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : dt.ToUniversalTime();
        }

        return dt.Kind == DateTimeKind.Local
            ? DateTime.SpecifyKind(dt.ToUniversalTime(), DateTimeKind.Unspecified)
            : DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
    }

    internal static NpgsqlDbType MapToNpgsqlDbType(string type)
    {
        return type switch
        {
            "int" or "integer" or "int4" => NpgsqlDbType.Integer,
            "smallint" or "int2" or "tinyint" => NpgsqlDbType.Smallint,
            "bigint" or "int8" => NpgsqlDbType.Bigint,
            "uuid" or "uniqueidentifier" or "guid" => NpgsqlDbType.Uuid,
            "boolean" or "bool" or "bit" => NpgsqlDbType.Boolean,
            "datetime" or "datetime2" or "timestamp" or "timestamp without time zone" => NpgsqlDbType.Timestamp,
            "timestamp with time zone" or "timestamptz" => NpgsqlDbType.TimestampTz,
            "date" => NpgsqlDbType.Date,
            "real" or "float4" => NpgsqlDbType.Real,
            "float" or "double precision" or "float8" => NpgsqlDbType.Double,
            "decimal" or "numeric" => NpgsqlDbType.Numeric,
            "json" => NpgsqlDbType.Json,
            "jsonb" => NpgsqlDbType.Jsonb,
            _ => NpgsqlDbType.Text
        };
    }

    internal bool HasActiveConnection => _connection != null;
    internal int BufferedRecordCount => _currentRecordIndex;
    internal bool IsBufferedNull(int colIndex, int rowIndex) => _nullIndicators[colIndex][rowIndex];
    internal int GetBufferedInt32(int colIndex, int rowIndex) => ((int[])_columnBuffers[colIndex])[rowIndex];
    internal short GetBufferedInt16(int colIndex, int rowIndex) => ((short[])_columnBuffers[colIndex])[rowIndex];
    internal float GetBufferedSingle(int colIndex, int rowIndex) => ((float[])_columnBuffers[colIndex])[rowIndex];
    internal double GetBufferedDouble(int colIndex, int rowIndex) => ((double[])_columnBuffers[colIndex])[rowIndex];
    internal DateTime GetBufferedDateTime(int colIndex, int rowIndex) => ((DateTime[])_columnBuffers[colIndex])[rowIndex];
    internal bool GetBufferedBoolean(int colIndex, int rowIndex) => ((bool[])_columnBuffers[colIndex])[rowIndex];
    internal Guid GetBufferedGuid(int colIndex, int rowIndex) => ((Guid[])_columnBuffers[colIndex])[rowIndex];
    internal string GetBufferedString(int colIndex, int rowIndex)
    {
        int offset = _stringOffsets[colIndex][rowIndex];
        int length = _stringLengths[colIndex][rowIndex];
        return System.Text.Encoding.UTF8.GetString(_stringBuffer, offset, length);
    }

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
