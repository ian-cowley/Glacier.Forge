using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Glacier.Forge;

public static class Program
{
    internal static Func<DatabaseType, string, string, Task<ColumnSchema[]>>? FetchSchemaOverride { get; set; }
    internal static Func<DatabaseType, IRelationalSink>? CreateSinkOverride { get; set; }
    internal static Func<System.IO.Stream>? OpenStdinOverride { get; set; }

    public static async Task<int> Main(string[] args)
    {
        // Parse Command Line Arguments
        string? dbTypeInput = null;
        string? connString = null;
        string? tableName = null;
        string? licenseKey = null;
        string? inputFilePath = null;
        string? customMapInput = null;
        string? dlqFilePath = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h" or "-?":
                    PrintHelp();
                    return 0;
                case "--db" or "-db" when i + 1 < args.Length:
                    dbTypeInput = args[++i];
                    break;
                case "--conn" or "--connection" or "-c" when i + 1 < args.Length:
                    connString = args[++i];
                    break;
                case "--table" or "-t" when i + 1 < args.Length:
                    tableName = args[++i];
                    break;
                case "--key" or "-k" when i + 1 < args.Length:
                    licenseKey = args[++i];
                    break;
                case "--file" or "-f" when i + 1 < args.Length:
                    inputFilePath = args[++i];
                    break;
                case "--map" or "-m" when i + 1 < args.Length:
                    customMapInput = args[++i];
                    break;
                case "--dlq-file" when i + 1 < args.Length:
                    dlqFilePath = args[++i];
                    break;
            }
        }

        // Check environment variable or license file if not passed via CLI
        if (string.IsNullOrWhiteSpace(licenseKey))
        {
            licenseKey = Environment.GetEnvironmentVariable("GLACIER_LICENSE");
        }
        if (string.IsNullOrWhiteSpace(licenseKey) && System.IO.File.Exists("license.lic"))
        {
            try
            {
                licenseKey = System.IO.File.ReadAllText("license.lic").Trim();
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"[Glacier.Forge] Could not read license.lic: {ex.Message}");
            }
        }

        // Glacier.Forge is 100% Free and Open-Source under the MIT license.
        // Optional verification if an enterprise audit key is supplied:
        if (!string.IsNullOrWhiteSpace(licenseKey))
        {
            if (!LicenseManager.ValidateLicense(licenseKey))
            {
                return 1;
            }
        }
        else
        {
            Console.WriteLine("Glacier.Forge: Running in Free & Open-Source Mode (MIT).");
        }

        if (string.IsNullOrWhiteSpace(dbTypeInput) || string.IsNullOrWhiteSpace(tableName))
        {
            Console.Error.WriteLine("Error: Missing required database arguments.");
            PrintHelp();
            return 1;
        }

        DatabaseType dbType;
        if (dbTypeInput.Equals("sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            dbType = DatabaseType.SqlServer;
        }
        else if (dbTypeInput.Equals("postgres", StringComparison.OrdinalIgnoreCase) || 
                 dbTypeInput.Equals("pg", StringComparison.OrdinalIgnoreCase))
        {
            dbType = DatabaseType.Postgres;
        }
        else
        {
            Console.Error.WriteLine($"Error: Unsupported database type '{dbTypeInput}'.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(connString))
        {
            connString = GetConnectionStringFromConfig(dbType);
            if (string.IsNullOrWhiteSpace(connString))
            {
                Console.Error.WriteLine("Error: Connection string not provided via '-c' and not found in appsettings.json.");
                return 1;
            }
        }

        Console.WriteLine($"Starting ingestion engine...");
        Console.WriteLine($"Database Type: {dbType}");
        Console.WriteLine($"Target Table:  {tableName}");

        try
        {
            // 1. Fetch Database Schema Columns
            Console.WriteLine("Fetching database schema...");
            ColumnSchema[] columns = FetchSchemaOverride != null
                ? await FetchSchemaOverride(dbType, connString, tableName)
                : await FetchSchemaAsync(dbType, connString, tableName);
            if (columns.Length == 0)
            {
                Console.Error.WriteLine($"Error: No columns found for table '{tableName}'. Ensure table exists and connection string is correct.");
                return 1;
            }

            Console.WriteLine($"Discovered {columns.Length} columns:");
            foreach (var col in columns)
            {
                Console.WriteLine($"  [{col.Index}] {col.ColumnName} ({col.DataType}, Nullable={col.IsNullable}, MaxLength={col.MaxLength})");
            }

            // 2. Parse Custom Mappings
            var customMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(customMapInput))
            {
                var pairs = customMapInput.Split(',');
                foreach (var pair in pairs)
                {
                    var parts = pair.Split(':');
                    if (parts.Length == 2)
                    {
                        customMappings[parts[0].Trim()] = parts[1].Trim();
                    }
                }
            }

            // 3. Load Schema into Validator
            var validator = new SchemaValidator();
            validator.LoadSchema(columns, customMappings);

            // 3. Initialize Sink
            await using IRelationalSink sink = CreateSinkOverride != null
                ? CreateSinkOverride(dbType)
                : dbType switch
                {
                    DatabaseType.SqlServer => new SqlServerSink(),
                    DatabaseType.Postgres => new PostgresSink(),
                    _ => throw new InvalidOperationException()
                };

            await sink.InitializeAsync(connString, tableName, columns);

            // 4. Ingest from file or stdin
            await using System.IO.FileStream? dlqStream = OpenDlqFileStream(dlqFilePath);

            if (!string.IsNullOrWhiteSpace(inputFilePath))
            {
                if (!System.IO.File.Exists(inputFilePath))
                {
                    Console.Error.WriteLine($"Error: Input file '{inputFilePath}' not found.");
                    return 1;
                }

                Console.WriteLine($"Reading from file: {inputFilePath}...");
                if (dlqStream == null)
                {
                    await IngestFileAsync(inputFilePath, sink, validator, columns);
                }
                else
                {
                    await IngestFileWithDlqAsync(inputFilePath, sink, validator, columns, dlqStream);
                }
            }
            else
            {
                var stdinStream = OpenStdinOverride?.Invoke() ?? Console.OpenStandardInput();
                var reader = PipeReader.Create(stdinStream);

                Console.WriteLine("Listening to stdin for JSONL streaming...");
                await IngestStreamAsync(reader, sink, validator, columns, dlqStream);
            }

            if (dlqStream != null)
            {
                await dlqStream.FlushAsync();
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Execution failed: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
    }

    private static async Task<ColumnSchema[]> FetchSchemaAsync(DatabaseType dbType, string connectionString, string tableName)
    {
        var columns = new List<ColumnSchema>();

        if (dbType == DatabaseType.SqlServer)
        {
            using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();

            string query = """
                SELECT 
                    c.name AS ColumnName,
                    t.name AS DataType,
                    c.is_nullable AS IsNullable,
                    CASE 
                        WHEN t.name IN ('nvarchar', 'nchar') THEN (CASE WHEN c.max_length > 0 THEN c.max_length / 2 ELSE c.max_length END)
                        WHEN t.name IN ('varchar', 'char') THEN c.max_length 
                        ELSE -1 
                    END AS MaxLength
                FROM sys.columns c
                JOIN sys.types t ON c.user_type_id = t.user_type_id
                WHERE c.object_id = OBJECT_ID(@TableName)
                ORDER BY c.column_id;
                """;

            using var cmd = new SqlCommand(query, conn);
            cmd.Parameters.AddWithValue("@TableName", tableName);

            using var reader = await cmd.ExecuteReaderAsync();
            return await ReadSqlServerColumnsAsync(reader);
        }
        else if (dbType == DatabaseType.Postgres)
        {
            using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();

            (string schemaName, string rawTableName) = ParsePostgresTableName(tableName);

            string query = """
                SELECT 
                    column_name AS ColumnName,
                    data_type AS DataType,
                    CASE WHEN is_nullable = 'YES' THEN 1 ELSE 0 END AS IsNullable,
                    COALESCE(character_maximum_length, -1) AS MaxLength
                FROM information_schema.columns
                WHERE table_name = @TableName AND table_schema = @TableSchema
                ORDER BY ordinal_position;
                """;

            using var cmd = new NpgsqlCommand(query, conn);
            cmd.Parameters.AddWithValue("@TableName", rawTableName);
            cmd.Parameters.AddWithValue("@TableSchema", schemaName);

            using var reader = await cmd.ExecuteReaderAsync();
            return await ReadPostgresColumnsAsync(reader);
        }

        return [.. columns];
    }

    internal static (string SchemaName, string RawTableName) ParsePostgresTableName(string tableName)
    {
        int dotIndex = tableName.IndexOf('.');
        if (dotIndex >= 0)
        {
            return (tableName[..dotIndex], tableName[(dotIndex + 1)..]);
        }

        return ("public", tableName);
    }

    internal static async Task<ColumnSchema[]> ReadSqlServerColumnsAsync(System.Data.Common.DbDataReader reader)
    {
        var columns = new List<ColumnSchema>();
        int index = 0;
        while (await reader.ReadAsync())
        {
            columns.Add(new ColumnSchema
            {
                Index = index++,
                ColumnName = reader.GetString(0),
                DataType = reader.GetString(1),
                IsNullable = reader.GetBoolean(2),
                MaxLength = reader.GetInt32(3)
            });
        }
        return [.. columns];
    }

    internal static async Task<ColumnSchema[]> ReadPostgresColumnsAsync(System.Data.Common.DbDataReader reader)
    {
        var columns = new List<ColumnSchema>();
        int index = 0;
        while (await reader.ReadAsync())
        {
            columns.Add(new ColumnSchema
            {
                Index = index++,
                ColumnName = reader.GetString(0),
                DataType = reader.GetString(1),
                IsNullable = reader.GetInt32(2) == 1,
                MaxLength = reader.GetInt32(3)
            });
        }
        return [.. columns];
    }

    private static System.IO.FileStream? OpenDlqFileStream(string? dlqFilePath)
    {
        if (string.IsNullOrWhiteSpace(dlqFilePath))
        {
            return null;
        }

        string? dlqDir = System.IO.Path.GetDirectoryName(dlqFilePath);
        if (!string.IsNullOrWhiteSpace(dlqDir))
        {
            System.IO.Directory.CreateDirectory(dlqDir);
        }

        return new System.IO.FileStream(
            dlqFilePath,
            System.IO.FileMode.Create,
            System.IO.FileAccess.Write,
            System.IO.FileShare.Read,
            bufferSize: 65536,
            System.IO.FileOptions.SequentialScan);
    }

    private static void WriteDlqLine(System.IO.Stream dlqStream, ReadOnlySpan<byte> lineBytes)
    {
        dlqStream.Write(lineBytes);
        dlqStream.WriteByte((byte)'\n');
    }

    internal static async Task IngestStreamAsync(
        PipeReader reader,
        IRelationalSink sink,
        SchemaValidator validator,
        ColumnSchema[] schema,
        System.IO.Stream? dlqStream = null)
    {
        const int maxBatchSize = 10000;
        const long maxLineBytes = 16L * 1024 * 1024;
        int processedCount = 0;
        int successCount = 0;
        int failCount = 0;

        while (true)
        {
            ReadResult result = await reader.ReadAsync();
            ReadOnlySequence<byte> buffer = result.Buffer;

            while (TryReadLine(ref buffer, out ReadOnlySequence<byte> line))
            {
                if (line.Length > maxLineBytes)
                {
                    throw new System.IO.InvalidDataException($"Input JSON line exceeds maximum allowed size ({maxLineBytes} bytes).");
                }
                processedCount++;

                bool success = ProcessLine(line, sink, validator, schema, processedCount, dlqStream);
                if (success)
                {
                    successCount++;
                    if (successCount % maxBatchSize == 0)
                    {
                        await sink.FlushBatchAsync();
                    }
                }
                else
                {
                    failCount++;
                }
            }

            if (buffer.Length > maxLineBytes)
            {
                throw new System.IO.InvalidDataException($"Input stream buffered line exceeds maximum allowed size ({maxLineBytes} bytes) without newline.");
            }

            reader.AdvanceTo(buffer.Start, buffer.End);

            if (result.IsCompleted)
            {
                if (!buffer.IsEmpty)
                {
                    processedCount++;
                    bool success = ProcessLine(buffer, sink, validator, schema, processedCount, dlqStream);
                    if (success)
                        successCount++;
                    else
                        failCount++;
                }
                break;
            }
        }

        await sink.FlushBatchAsync();
        if (dlqStream != null)
        {
            await dlqStream.FlushAsync();
        }
        Console.WriteLine($"Ingestion completed. Total parsed: {processedCount}, Imported: {successCount}, Rejected/Dropped (DLQ): {failCount}");
    }

    private static Task IngestFileAsync(string filePath, IRelationalSink sink, SchemaValidator validator, ColumnSchema[] schema)
        => IngestFileWithDlqAsync(filePath, sink, validator, schema, dlqStream: null);

    internal static async Task IngestFileWithDlqAsync(
        string filePath,
        IRelationalSink sink,
        SchemaValidator validator,
        ColumnSchema[] schema,
        System.IO.Stream? dlqStream)
    {
        var fileInfo = new System.IO.FileInfo(filePath);
        int processedCount = 0;
        int successCount = 0;
        int failCount = 0;
        int bufferedInCurrentBatch = 0;
        const int maxBatchSize = 10000;

        await HybridIoDispatcher.ProcessFileAsync(filePath, fileInfo.Length, async data =>
        {
            int offset = 0;
            while (offset < data.Length)
            {
                bool needsFlush = ProcessChunkUntilBatchFull(
                    data.Span[offset..],
                    sink,
                    validator,
                    schema,
                    dlqStream,
                    maxBatchSize,
                    ref offset,
                    ref processedCount,
                    ref successCount,
                    ref failCount,
                    ref bufferedInCurrentBatch);

                if (needsFlush)
                {
                    await sink.FlushBatchAsync();
                    bufferedInCurrentBatch = 0;
                }
            }
        });

        await sink.FlushBatchAsync();
        if (dlqStream != null)
        {
            await dlqStream.FlushAsync();
        }
        Console.WriteLine($"Ingestion completed. Total parsed: {processedCount}, Imported: {successCount}, Rejected/Dropped (DLQ): {failCount}");
    }

    private static bool ProcessChunkUntilBatchFull(
        ReadOnlySpan<byte> remaining,
        IRelationalSink sink,
        SchemaValidator validator,
        ColumnSchema[] schema,
        System.IO.Stream? dlqStream,
        int maxBatchSize,
        ref int offset,
        ref int processedCount,
        ref int successCount,
        ref int failCount,
        ref int bufferedInCurrentBatch)
    {
        int localConsumed = 0;
        while (remaining.Length > 0)
        {
            int nextNewline = remaining.IndexOf((byte)'\n');
            ReadOnlySpan<byte> lineBytes;
            int consumedForLine;
            if (nextNewline >= 0)
            {
                lineBytes = remaining[..nextNewline];
                consumedForLine = nextNewline + 1;
            }
            else
            {
                lineBytes = remaining;
                consumedForLine = remaining.Length;
            }

            localConsumed += consumedForLine;
            remaining = remaining[consumedForLine..];

            if (lineBytes.Length > 0 && lineBytes[^1] == (byte)'\r')
            {
                lineBytes = lineBytes[..^1];
            }

            if (lineBytes.IsEmpty) continue;

            processedCount++;

            bool success = ProcessRecord(lineBytes, sink, validator, schema);
            if (success)
            {
                successCount++;
                bufferedInCurrentBatch++;
                if (bufferedInCurrentBatch >= maxBatchSize)
                {
                    offset += localConsumed;
                    return true;
                }
            }
            else
            {
                failCount++;
                Console.Error.WriteLine($"[DLQ] Rejected invalid record #{processedCount} ({lineBytes.Length} bytes).");
                if (dlqStream != null)
                {
                    WriteDlqLine(dlqStream, lineBytes);
                }
            }
        }

        offset += localConsumed;
        return false;
    }

    private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        SequencePosition? position = buffer.PositionOf((byte)'\n');
        if (position == null)
        {
            line = default;
            return false;
        }

        line = buffer.Slice(0, position.Value);
        buffer = buffer.Slice(buffer.GetPosition(1, position.Value));
        return true;
    }

    private static bool ProcessLine(
        ReadOnlySequence<byte> line,
        IRelationalSink sink,
        SchemaValidator validator,
        ColumnSchema[] schema,
        int recordNumber,
        System.IO.Stream? dlqStream)
    {
        int byteLength = (int)line.Length;
        if (byteLength == 0) return false;

        byte[]? rentedBytes = null;
        Span<byte> byteSpan = byteLength <= 2048 
            ? stackalloc byte[2048] 
            : (rentedBytes = System.Buffers.ArrayPool<byte>.Shared.Rent(byteLength));

        try
        {
            line.CopyTo(byteSpan);
            Span<byte> lineBytes = byteSpan[..byteLength];
            
            if (lineBytes.Length > 0 && lineBytes[^1] == (byte)'\r')
            {
                lineBytes = lineBytes[..^1];
            }

            if (lineBytes.IsEmpty) return false;

            bool success = ProcessRecord(lineBytes, sink, validator, schema);
            if (!success)
            {
                Console.Error.WriteLine($"[DLQ] Rejected invalid record #{recordNumber} ({lineBytes.Length} bytes).");
                if (dlqStream != null)
                {
                    WriteDlqLine(dlqStream, lineBytes);
                }
            }
            return success;
        }
        finally
        {
            if (rentedBytes != null)
                System.Buffers.ArrayPool<byte>.Shared.Return(rentedBytes);
        }
    }

    public static bool ProcessRecord(ReadOnlySpan<byte> byteLine, IRelationalSink sink, SchemaValidator validator, ColumnSchema[] schema)
    {
        sink.StartRecord();

        bool recordValid = true;
        bool[]? rentedPresent = null;
        Span<bool> presentFields = schema.Length <= 1024
            ? stackalloc bool[schema.Length]
            : (rentedPresent = ArrayPool<bool>.Shared.Rent(schema.Length)).AsSpan(0, schema.Length);
        presentFields.Clear();
        Span<byte> unescapeScratch = stackalloc byte[1024];

        try
        {
            try
            {
                var reader = new System.Text.Json.Utf8JsonReader(byteLine);

                if (!reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
                {
                    sink.EndRecord(false, byteLine);
                    return false;
                }

                bool sawEndObject = false;
                while (reader.Read())
                {
                    if (reader.TokenType == System.Text.Json.JsonTokenType.EndObject)
                    {
                        sawEndObject = true;
                        break;
                    }

                    if (reader.TokenType == System.Text.Json.JsonTokenType.PropertyName)
                    {
                        bool matched;
                        ColumnSchema colSchema;

                        if (reader.HasValueSequence || reader.ValueSpan.IndexOf((byte)'\\') >= 0)
                        {
                            int maxPropBytes = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
                            if (maxPropBytes <= unescapeScratch.Length)
                            {
                                int propLen = reader.CopyString(unescapeScratch);
                                matched = validator.TryMatchColumn(unescapeScratch[..propLen], out colSchema);
                            }
                            else
                            {
                                byte[] rentedProp = ArrayPool<byte>.Shared.Rent(maxPropBytes);
                                try
                                {
                                    int propLen = reader.CopyString(rentedProp);
                                    matched = validator.TryMatchColumn(rentedProp.AsSpan(0, propLen), out colSchema);
                                }
                                finally
                                {
                                    ArrayPool<byte>.Shared.Return(rentedProp);
                                }
                            }
                        }
                        else
                        {
                            matched = validator.TryMatchColumn(reader.ValueSpan, out colSchema);
                        }

                        if (matched)
                        {
                            if (!reader.Read())
                            {
                                recordValid = false;
                                break;
                            }

                            if (SchemaValidator.IsValidFormat(colSchema, ref reader))
                            {
                                if (reader.TokenType == System.Text.Json.JsonTokenType.Null)
                                {
                                    sink.WriteField(colSchema.Index, ReadOnlySpan<byte>.Empty, byteLine, FieldValueKind.Null);
                                }
                                else if (colSchema.DataTypeLower is "json" or "jsonb")
                                {
                                    int start = (int)reader.TokenStartIndex;
                                    if (reader.TokenType is System.Text.Json.JsonTokenType.StartObject or System.Text.Json.JsonTokenType.StartArray)
                                    {
                                        if (!reader.TrySkip())
                                        {
                                            recordValid = false;
                                            break;
                                        }
                                    }
                                    int end = (int)reader.BytesConsumed;
                                    sink.WriteField(colSchema.Index, byteLine.Slice(start, end - start), byteLine, FieldValueKind.RawJson);
                                }
                                else if (reader.TokenType == System.Text.Json.JsonTokenType.True)
                                {
                                    sink.WriteField(colSchema.Index, "true"u8, byteLine, FieldValueKind.BooleanTrue);
                                }
                                else if (reader.TokenType == System.Text.Json.JsonTokenType.False)
                                {
                                    sink.WriteField(colSchema.Index, "false"u8, byteLine, FieldValueKind.BooleanFalse);
                                }
                                else if (reader.TokenType == System.Text.Json.JsonTokenType.String && (reader.HasValueSequence || reader.ValueSpan.IndexOf((byte)'\\') >= 0))
                                {
                                    int maxValBytes = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
                                    if (maxValBytes <= unescapeScratch.Length)
                                    {
                                        int written = reader.CopyString(unescapeScratch);
                                        sink.WriteField(colSchema.Index, unescapeScratch[..written], byteLine, FieldValueKind.ScalarOrString);
                                    }
                                    else
                                    {
                                        byte[] rentedVal = ArrayPool<byte>.Shared.Rent(maxValBytes);
                                        try
                                        {
                                            int written = reader.CopyString(rentedVal);
                                            sink.WriteField(colSchema.Index, rentedVal.AsSpan(0, written), byteLine, FieldValueKind.ScalarOrString);
                                        }
                                        finally
                                        {
                                            ArrayPool<byte>.Shared.Return(rentedVal);
                                        }
                                    }
                                }
                                else
                                {
                                    sink.WriteField(colSchema.Index, reader.ValueSpan, byteLine, FieldValueKind.ScalarOrString);
                                }

                                presentFields[colSchema.Index] = true;
                            }
                            else
                            {
                                recordValid = false;
                                break;
                            }
                        }
                        else
                        {
                            if (!reader.Read())
                            {
                                recordValid = false;
                                break;
                            }

                            if (reader.TokenType is System.Text.Json.JsonTokenType.StartObject or System.Text.Json.JsonTokenType.StartArray)
                            {
                                if (!reader.TrySkip())
                                {
                                    recordValid = false;
                                    break;
                                }
                            }
                        }
                    }
                }

                if (recordValid && (!sawEndObject || reader.Read()))
                {
                    recordValid = false;
                }
            }
            catch
            {
                recordValid = false;
            }

            if (recordValid)
            {
                for (int i = 0; i < schema.Length; i++)
                {
                    if (!presentFields[i] && !schema[i].IsNullable)
                    {
                        recordValid = false;
                        break;
                    }
                }
            }

            sink.EndRecord(recordValid, byteLine);
            return recordValid;
        }
        finally
        {
            if (rentedPresent != null)
            {
                ArrayPool<bool>.Shared.Return(rentedPresent);
            }
        }
    }

    private static string? GetConnectionStringFromConfig(DatabaseType dbType)
    {
        string? connStr = null;

        // 1. Try reading from appsettings.json
        try
        {
            string configPath = System.IO.Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (System.IO.File.Exists(configPath))
            {
                byte[] jsonBytes = System.IO.File.ReadAllBytes(configPath);
                var config = System.Text.Json.JsonSerializer.Deserialize(
                    jsonBytes,
                    LicenseJsonContext.Default.AppConfig);

                if (config?.ConnectionStrings != null)
                {
                    connStr = dbType switch
                    {
                        DatabaseType.SqlServer => config.ConnectionStrings.SqlServer,
                        DatabaseType.Postgres => config.ConnectionStrings.Postgres,
                        _ => null
                    };
                }
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"[Glacier.Forge] Could not read appsettings.json: {ex.Message}");
        }

        // 2. Fall back to User Secrets if placeholder or missing
        if (string.IsNullOrWhiteSpace(connStr) || connStr.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string userSecretsFolder = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft",
                    "UserSecrets",
                    "f34b054f-c873-4b64-9d11-bb0b3f033a4a");
                string secretsPath = System.IO.Path.Combine(userSecretsFolder, "secrets.json");

                if (System.IO.File.Exists(secretsPath))
                {
                    byte[] secretsBytes = System.IO.File.ReadAllBytes(secretsPath);
                    var config = System.Text.Json.JsonSerializer.Deserialize(
                        secretsBytes,
                        LicenseJsonContext.Default.AppConfig);

                    if (config?.ConnectionStrings != null)
                    {
                        string? secretConn = dbType switch
                        {
                            DatabaseType.SqlServer => config.ConnectionStrings.SqlServer,
                            DatabaseType.Postgres => config.ConnectionStrings.Postgres,
                            _ => null
                        };
                        if (!string.IsNullOrWhiteSpace(secretConn))
                        {
                            connStr = secretConn;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                System.Diagnostics.Trace.TraceWarning($"[Glacier.Forge] Could not read user secrets: {ex.Message}");
            }
        }

        return connStr;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
        Glacier.Forge - Zero-Allocation Streaming Ingestion Engine
        100% Free and Open-Source under the MIT License.

        Usage:
          Glacier.Forge --db <sqlserver|postgres> --table <schema.table_name> [options]

        Options:
          --db, -db <sqlserver|postgres|pg>        Target database engine (Required)
          --table, -t <table_name>                 Target table name (e.g. dbo.users or public.users) (Required)
          --conn, --connection, -c <conn_string>   Database connection string (falls back to config/secrets)
          --file, -f <file_path>                   JSONL file path (if omitted, streams from stdin)
          --dlq-file <file_path>                   Write rejected raw JSONL records to a dead-letter file
          --map, -m <json_key:col_name,...>        Map arbitrary JSON property names to DB columns
          --key, -k <license_key>                  Optional enterprise audit license key
          --help, -h                               Display this help information
        """);
    }
}
