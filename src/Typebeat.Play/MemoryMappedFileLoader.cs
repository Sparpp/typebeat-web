// Browser replacement for NMeCab's file mappings. Compiled only into LibNMeCab.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace NMeCab.Core;

public sealed class MemoryMappedFileLoader : IDisposable
{
    // The importer, surface index and tagger all read the same immutable arrays.
    private static readonly Dictionary<string, byte[]> files = new();

    public static void Install(string name, byte[] data)
    {
        int size = name switch
        {
            "char.bin" => 262496,
            "matrix.bin" => 3463716,
            "sys.dic" => 49205956,
            "unk.dic" => 5690,
            _ => throw new InvalidDataException(name),
        };
        if (data.Length != size)
            throw new InvalidDataException($"Invalid IPAdic file {name}");
        files.Add(name, data);
    }

    public static byte[] Read(string path) => files[Path.GetFileName(path)];

    private GCHandle handle;
    public long FileSize { get; private set; }

    public unsafe byte* Invoke(string file)
    {
        if (handle.IsAllocated)
            throw new InvalidOperationException();

        byte[] data = Read(file);
        FileSize = data.LongLength;
        handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        return (byte*)handle.AddrOfPinnedObject();
    }

    public void Dispose()
    {
        release();
        GC.SuppressFinalize(this);
    }

    private void release()
    {
        if (handle.IsAllocated)
            handle.Free();
    }

    ~MemoryMappedFileLoader() => release();
}
