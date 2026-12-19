using System;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Glacier.Forge.Tests;

public sealed class Wave1bHardeningTests
{
    private static ColumnSchema[] CreateMixedSchema() =>
    [
        new ColumnSchema { Index = 0, ColumnName = "i", DataType = "int", IsNullable = true },
        new ColumnSchema { Index = 1, ColumnName = "b", DataType = "bigint", IsNullable = true },
        new ColumnSchema { Index = 2, ColumnName = "r", DataType = "real", IsNullable = true },
        new ColumnSchema { Index = 3, ColumnName = "f", DataType = "float", IsNullable = true },
        new ColumnSchema { Index = 4, ColumnName = "d", DataType = "decimal", IsNullable = true },
        new ColumnSchema { Index = 5, ColumnName = "u", DataType = "uuid", IsNullable = true },
        new ColumnSchema { Index = 6, ColumnName = "t", DataType = "datetime", IsNullable = true }
    ];

    [Fact]
    public async Task PostgresSink_JsonBooleanIntoNonStringColumns_DoesNotThrowNullReference()
    {
        var schema = CreateMixedSchema();
        var validator = new SchemaValidator();
        validator.LoadSchema(schema);
        var sink = new PostgresSink();
        await sink.InitializeAsync("Host=localhost;Database=test", "public.tbl", schema);

        byte[] row = Encoding.UTF8.GetBytes("""{"i":true,"b":true,"r":false,"f":true,"d":false,"u":true,"t":false}""");
        Program.ProcessRecord(row, sink, validator, schema);

        if (sink.BufferedRecordCount > 0)
        {
            Assert.Equal(1, sink.GetBufferedInt32(0, 0));
            Assert.True(sink.IsBufferedNull(2, 0));
            Assert.True(sink.IsBufferedNull(3, 0));
            Assert.True(sink.IsBufferedNull(4, 0));
            Assert.True(sink.IsBufferedNull(5, 0));
            Assert.True(sink.IsBufferedNull(6, 0));
        }
    }

    [Fact]
    public void SqlServerSink_JsonBooleanIntoNonStringColumns_DoesNotThrowNullReference()
    {
        var schema = CreateMixedSchema();
        var validator = new SchemaValidator();
        validator.LoadSchema(schema);
        var sink = new SqlServerSink();
        sink.InitializeBuffersForTesting(schema);

        byte[] row = Encoding.UTF8.GetBytes("""{"i":true,"b":true,"r":false,"f":true,"d":false,"u":true,"t":false}""");
        Program.ProcessRecord(row, sink, validator, schema);
    }

    [Fact]
    public async Task PostgresSink_TrailingGarbageInNumeric_DoesNotPartiallyParse()
    {
        var schema = new[] { new ColumnSchema { Index = 0, ColumnName = "n", DataType = "int", IsNullable = true } };
        var validator = new SchemaValidator();
        validator.LoadSchema(schema);
        var sink = new PostgresSink();
        await sink.InitializeAsync("Host=localhost;Database=test", "public.tbl", schema);

        byte[] row = Encoding.UTF8.GetBytes("""{"n":"123abc"}""");
        Program.ProcessRecord(row, sink, validator, schema);
        if (sink.BufferedRecordCount > 0)
        {
            Assert.True(sink.IsBufferedNull(0, 0));
        }
    }

    [Fact]
    public void LicenseManager_SettersAreInternal()
    {
        var pkSetter = typeof(LicenseManager).GetProperty(nameof(LicenseManager.PublicKeyPem))!.SetMethod;
        var dtSetter = typeof(LicenseManager).GetProperty(nameof(LicenseManager.OverrideBuildDate))!.SetMethod;
        Assert.NotNull(pkSetter);
        Assert.NotNull(dtSetter);
        Assert.False(pkSetter!.IsPublic);
        Assert.False(dtSetter!.IsPublic);
    }

    [Fact]
    public async Task IngestStreamAsync_RejectsOversizedLineWithoutNewline()
    {
        var schema = new[] { new ColumnSchema { Index = 0, ColumnName = "v", DataType = "text", IsNullable = true } };
        var validator = new SchemaValidator();
        validator.LoadSchema(schema);
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await pipe.Writer.WriteAsync(new byte[16 * 1024 * 1024 + 1024]);
        pipe.Writer.Complete();

        var sink = new SqlServerSink();
        sink.InitializeBuffersForTesting(schema);
        await Assert.ThrowsAsync<InvalidDataException>(() => Program.IngestStreamAsync(pipe.Reader, sink, validator, schema));
    }
}
