using System;
using System.Buffers;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Glacier.Forge;

/// <summary>
/// Delegate for zero-allocation processing of raw file data spans.
/// </summary>
public delegate void FileDataProcessor(ReadOnlySpan<byte> data);

/// <summary>
/// Hybrid I/O Dispatcher that routes I/O patterns based on file size
/// to bypass stream buffer overhead and utilize zero-copy memory mapping or pooled array blocks.
/// </summary>
public static class HybridIoDispatcher
{
    private const long OneMegaByte = 1024 * 1024;
    private const int DefaultMaxSpanChunk = 1024 * 1024 * 1024;
    internal static int MaxSpanChunkSizeForTesting { get; set; } = DefaultMaxSpanChunk;

    public static void ProcessFile(string path, long length, FileDataProcessor processor)
    {
        if (length <= 0)
        {
            processor([]);
            return;
        }

        if (length < OneMegaByte)
        {
            ProcessRentedArray(path, (int)length, processor);
        }
        else
        {
            ProcessMemoryMapped(path, length, processor);
        }
    }

    public static Task ProcessFileAsync(
        string path,
        long length,
        Func<ReadOnlyMemory<byte>, Task> processor,
        CancellationToken cancellationToken = default)
    {
        if (length <= 0)
        {
            return processor(ReadOnlyMemory<byte>.Empty);
        }

        if (length < OneMegaByte)
        {
            return ProcessRentedArrayAsync(path, (int)length, processor, cancellationToken);
        }

        return ProcessMemoryMappedAsync(path, length, processor, cancellationToken);
    }

    private static void ProcessRentedArray(string path, int length, FileDataProcessor processor)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            using SafeFileHandle handle = File.OpenHandle(
                path, 
                FileMode.Open, 
                FileAccess.Read, 
                FileShare.Read, 
                FileOptions.SequentialScan
            );

            int totalBytesRead = 0;
            while (totalBytesRead < length)
            {
                int bytesRead = RandomAccess.Read(handle, rented.AsSpan(totalBytesRead, length - totalBytesRead), totalBytesRead);
                if (bytesRead == 0) break;
                totalBytesRead += bytesRead;
            }
            processor(rented.AsSpan(0, totalBytesRead));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async Task ProcessRentedArrayAsync(
        string path,
        int length,
        Func<ReadOnlyMemory<byte>, Task> processor,
        CancellationToken cancellationToken)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            using SafeFileHandle handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileOptions.SequentialScan | FileOptions.Asynchronous
            );

            int totalBytesRead = 0;
            while (totalBytesRead < length)
            {
                int bytesRead = await RandomAccess.ReadAsync(
                    handle,
                    rented.AsMemory(totalBytesRead, length - totalBytesRead),
                    totalBytesRead,
                    cancellationToken);
                if (bytesRead == 0) break;
                totalBytesRead += bytesRead;
            }

            await processor(rented.AsMemory(0, totalBytesRead));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ProcessMemoryMapped(string path, long requestedLength, FileDataProcessor processor)
    {
        using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1,
            FileOptions.SequentialScan);

        long actualLength = Math.Min(requestedLength, fs.Length);
        if (actualLength <= 0)
        {
            processor([]);
            return;
        }

        using var mmf = MemoryMappedFile.CreateFromFile(
            fs,
            mapName: null,
            capacity: actualLength,
            MemoryMappedFileAccess.Read,
            HandleInheritability.None,
            leaveOpen: false);
        using var accessor = mmf.CreateViewAccessor(0, actualLength, MemoryMappedFileAccess.Read);
        
        unsafe
        {
            byte* pointer = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            try
            {
                byte* start = pointer + accessor.PointerOffset;
                long effectiveLength = Math.Min(actualLength, accessor.Capacity);

                // ReadOnlySpan length is limited to int.MaxValue (2GB).
                // If effectiveLength is within int.MaxValue (and any test chunk cap), process in one contiguous span.
                int maxSpanChunk = MaxSpanChunkSizeForTesting;
                if (effectiveLength <= int.MaxValue && (maxSpanChunk >= DefaultMaxSpanChunk || effectiveLength <= maxSpanChunk))
                {
                    var fileData = new ReadOnlySpan<byte>(start, (int)effectiveLength);
                    processor(fileData);
                }
                else
                {
                    long remaining = effectiveLength;
                    long offset = 0;
                    while (remaining > 0)
                    {
                        if (remaining <= maxSpanChunk)
                        {
                            var fileData = new ReadOnlySpan<byte>(start + offset, (int)remaining);
                            processor(fileData);
                            break;
                        }

                        // Search backwards from maxSpanChunk for the last newline to preserve JSON lines
                        int candidateChunk = maxSpanChunk;
                        while (candidateChunk > 0 && *(start + offset + candidateChunk - 1) != (byte)'\n')
                        {
                            candidateChunk--;
                        }

                        if (candidateChunk == 0)
                        {
                            candidateChunk = maxSpanChunk;
                        }

                        var fileDataChunk = new ReadOnlySpan<byte>(start + offset, candidateChunk);
                        processor(fileDataChunk);
                        offset += candidateChunk;
                        remaining -= candidateChunk;
                    }
                }
            }
            finally
            {
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    private static async Task ProcessMemoryMappedAsync(
        string path,
        long requestedLength,
        Func<ReadOnlyMemory<byte>, Task> processor,
        CancellationToken cancellationToken)
    {
        using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1,
            FileOptions.SequentialScan);

        long actualLength = Math.Min(requestedLength, fs.Length);
        if (actualLength <= 0)
        {
            await processor(ReadOnlyMemory<byte>.Empty);
            return;
        }

        using var mmf = MemoryMappedFile.CreateFromFile(
            fs,
            mapName: null,
            capacity: actualLength,
            MemoryMappedFileAccess.Read,
            HandleInheritability.None,
            leaveOpen: false);
        using var accessor = mmf.CreateViewAccessor(0, actualLength, MemoryMappedFileAccess.Read);

        long effectiveLength = Math.Min(actualLength, accessor.Capacity);
        bool pointerAcquired = false;
        nint baseAddress = 0;

        try
        {
            baseAddress = AcquireBaseAddress(accessor);
            pointerAcquired = true;

            long offset = 0;
            long remaining = effectiveLength;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var manager = CreateChunkManager(baseAddress, offset, remaining, out offset, out remaining);
                await processor(manager.Memory);
            }
        }
        finally
        {
            if (pointerAcquired)
            {
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    private static unsafe nint AcquireBaseAddress(MemoryMappedViewAccessor accessor)
    {
        byte* pointer = null;
        accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        return (nint)(pointer + accessor.PointerOffset);
    }

    private static unsafe UnmanagedMemoryManager CreateChunkManager(
        nint baseAddress,
        long offset,
        long remaining,
        out long nextOffset,
        out long nextRemaining)
    {
        int maxSpanChunk = MaxSpanChunkSizeForTesting;
        byte* start = (byte*)baseAddress;

        int chunkLen;
        if (remaining <= maxSpanChunk)
        {
            chunkLen = (int)remaining;
            nextOffset = offset + chunkLen;
            nextRemaining = 0;
        }
        else
        {
            chunkLen = maxSpanChunk;
            while (chunkLen > 0 && *(start + offset + chunkLen - 1) != (byte)'\n')
            {
                chunkLen--;
            }

            if (chunkLen == 0)
            {
                chunkLen = maxSpanChunk;
            }

            nextOffset = offset + chunkLen;
            nextRemaining = remaining - chunkLen;
        }

        return new UnmanagedMemoryManager(start + offset, chunkLen);
    }

    private sealed unsafe class UnmanagedMemoryManager : MemoryManager<byte>
    {
        private byte* _pointer;
        private readonly int _length;

        public UnmanagedMemoryManager(byte* pointer, int length)
        {
            _pointer = pointer;
            _length = length;
        }

        public override Span<byte> GetSpan()
        {
            byte* ptr = _pointer;
            ObjectDisposedException.ThrowIf(ptr == null, this);
            return new Span<byte>(ptr, _length);
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            byte* ptr = _pointer;
            ObjectDisposedException.ThrowIf(ptr == null, this);
            if ((uint)elementIndex > (uint)_length)
                throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return new MemoryHandle(ptr + elementIndex);
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
            _pointer = null;
        }
    }
}
