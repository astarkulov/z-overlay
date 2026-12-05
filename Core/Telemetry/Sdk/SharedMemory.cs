using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ApexHUD.Core.Telemetry.Sdk;

/// <summary>Thrown when a read would leave the mapped region. The reader treats it as a corrupt header, never as data.</summary>
public sealed class SdkMemoryException : Exception
{
    public SdkMemoryException(string message) : base(message) { }
}

/// <summary>
/// Read-only, bounds-checked view of the irsdk shared memory. Every access is checked against
/// <see cref="Capacity"/> in 64-bit arithmetic, so a corrupt offset can never read outside the mapping.
/// Abstracted so tests can drive the reader with a byte array (corrupt headers, torn frames, tick overflow).
/// </summary>
public interface ISharedMemory : IDisposable
{
    long Capacity { get; }
    int ReadInt32(long offset);
    void Read(long offset, Span<byte> destination);
    /// <summary>True when the bytes at <paramref name="offset"/> equal <paramref name="expected"/> (no copy).</summary>
    bool ContentEquals(long offset, ReadOnlySpan<byte> expected);
}

internal static class MemoryBounds
{
    public static void Check(long offset, long length, long capacity)
    {
        if (offset < 0 || length < 0 || offset > capacity - length)
            throw new SdkMemoryException($"Read [{offset}, +{length}) outside the mapped region ({capacity} B)");
    }
}

/// <summary>The live mapping of Local\IRSDKMemMapFileName (read access only).</summary>
public sealed unsafe class MappedSharedMemory : ISharedMemory
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _base;
    private int _disposed;

    private MappedSharedMemory(MemoryMappedFile mmf, MemoryMappedViewAccessor view)
    {
        _mmf = mmf;
        _view = view;
        byte* p = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _base = p + _view.PointerOffset;
        Capacity = _view.Capacity;
    }

    public long Capacity { get; }

    /// <summary>Returns null when the mapping does not exist (iRacing not running) — the normal case.</summary>
    public static MappedSharedMemory? TryOpen(string name)
    {
        MemoryMappedFile? mmf = null;
        try
        {
            mmf = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            return new MappedSharedMemory(mmf, view);
        }
        catch (FileNotFoundException)
        {
            mmf?.Dispose();
            return null;
        }
        catch
        {
            mmf?.Dispose();
            throw;
        }
    }

    public int ReadInt32(long offset)
    {
        MemoryBounds.Check(offset, 4, Capacity);
        // Volatile: the sim writes this region concurrently; never let the JIT reuse an earlier read
        return Volatile.Read(ref Unsafe.AsRef<int>(_base + offset));
    }

    public void Read(long offset, Span<byte> destination)
    {
        MemoryBounds.Check(offset, destination.Length, Capacity);
        new ReadOnlySpan<byte>(_base + offset, destination.Length).CopyTo(destination);
    }

    public bool ContentEquals(long offset, ReadOnlySpan<byte> expected)
    {
        MemoryBounds.Check(offset, expected.Length, Capacity);
        return new ReadOnlySpan<byte>(_base + offset, expected.Length).SequenceEqual(expected);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _base = null;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _mmf.Dispose();
    }
}

/// <summary>Byte-array backed memory for tests and tools. <see cref="BeforeCopy"/> lets a test mutate the region mid-read.</summary>
public sealed class ArraySharedMemory : ISharedMemory
{
    public byte[] Bytes { get; }
    /// <summary>Invoked before each bulk copy with (offset, length): simulates the sim writing while we read.</summary>
    public Action<long, int>? BeforeCopy { get; set; }
    public bool IsDisposed { get; private set; }

    public ArraySharedMemory(byte[] bytes) { Bytes = bytes; }
    public long Capacity => Bytes.Length;

    public int ReadInt32(long offset)
    {
        ThrowIfDisposed();
        MemoryBounds.Check(offset, 4, Capacity);
        return BitConverter.ToInt32(Bytes, (int)offset);
    }

    public void Read(long offset, Span<byte> destination)
    {
        ThrowIfDisposed();
        MemoryBounds.Check(offset, destination.Length, Capacity);
        BeforeCopy?.Invoke(offset, destination.Length);
        Bytes.AsSpan((int)offset, destination.Length).CopyTo(destination);
    }

    public bool ContentEquals(long offset, ReadOnlySpan<byte> expected)
    {
        ThrowIfDisposed();
        MemoryBounds.Check(offset, expected.Length, Capacity);
        return Bytes.AsSpan((int)offset, expected.Length).SequenceEqual(expected);
    }

    public void WriteInt32(long offset, int value) => BitConverter.TryWriteBytes(Bytes.AsSpan((int)offset, 4), value);
    private void ThrowIfDisposed() { if (IsDisposed) throw new ObjectDisposedException(nameof(ArraySharedMemory)); }
    public void Dispose() => IsDisposed = true;
}

public enum SignalWaitResult
{
    /// <summary>The sim signalled "new data".</summary>
    Signaled,
    Timeout,
    /// <summary>The caller's cancellation token fired (shutdown / source switch).</summary>
    Cancelled,
    /// <summary>WAIT_FAILED or an unusable handle. The caller must not spin on it.</summary>
    Failed
}

/// <summary>The irsdk "data valid" event (Local\IRSDKDataValidEvent).</summary>
public interface ISdkDataSignal : IDisposable
{
    SignalWaitResult Wait(int timeoutMs, CancellationToken cancel);
    /// <summary>Win32 error of the last failed wait (diagnostics).</summary>
    int LastError { get; }
}

public sealed unsafe class NativeEventSignal : ISdkDataSignal
{
    private const uint Synchronize = 0x00100000;
    private const uint WaitObject0 = 0x00000000;
    private const uint WaitTimeout = 0x00000102;

    private readonly SafeWaitHandle _handle;

    private NativeEventSignal(SafeWaitHandle handle) { _handle = handle; }

    public int LastError { get; private set; }

    public static NativeEventSignal? TryOpen(string name)
    {
        IntPtr h = OpenEvent(Synchronize, false, name);
        return h == IntPtr.Zero ? null : new NativeEventSignal(new SafeWaitHandle(h, ownsHandle: true));
    }

    public SignalWaitResult Wait(int timeoutMs, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested) return SignalWaitResult.Cancelled;
        SafeWaitHandle? cancelHandle = cancel.CanBeCanceled ? cancel.WaitHandle.SafeWaitHandle : null;
        bool dataRef = false, cancelRef = false;
        try
        {
            // AddRef: a concurrent Dispose can never close a handle that is inside WaitForMultipleObjects
            _handle.DangerousAddRef(ref dataRef);
            IntPtr* handles = stackalloc IntPtr[2];
            handles[0] = _handle.DangerousGetHandle();
            uint count = 1;
            if (cancelHandle != null)
            {
                cancelHandle.DangerousAddRef(ref cancelRef);
                handles[1] = cancelHandle.DangerousGetHandle();
                count = 2;
            }
            uint r = WaitForMultipleObjects(count, handles, false, (uint)Math.Max(0, timeoutMs));
            if (r == WaitObject0) return SignalWaitResult.Signaled;
            if (count == 2 && r == WaitObject0 + 1) return SignalWaitResult.Cancelled;
            if (r == WaitTimeout) return SignalWaitResult.Timeout;
            LastError = Marshal.GetLastWin32Error();
            return SignalWaitResult.Failed;
        }
        catch (ObjectDisposedException)
        {
            return cancel.IsCancellationRequested ? SignalWaitResult.Cancelled : SignalWaitResult.Failed;
        }
        finally
        {
            if (dataRef) _handle.DangerousRelease();
            if (cancelRef) cancelHandle!.DangerousRelease();
        }
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenEvent(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint nCount, IntPtr* lpHandles, bool bWaitAll, uint dwMilliseconds);
}
