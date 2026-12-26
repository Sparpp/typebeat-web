// Browser replacement for NMeCab's file mappings. Compiled only into LibNMeCab.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace NMeCab.Core;

public sealed class MemoryMappedFileLoader : IDisposable
{
    // The importer, surface index and tagger all read the same immutable arrays.
    // Arrays are pulled from JS on first Japanese lookup so players who do not load
    // Japanese lyrics never allocate 50+ MB inside WebAssembly linear memory.
    private static readonly Dictionary<string, byte[]> files = new();

    public static Func<string, byte[]?>? ExternalReader { get; set; }

    public static void Install(string name, byte[] data)
    {
        validate(name, data);
        files[name] = data;
    }

    private static void validate(string name, byte[] data)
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
    }

    public static byte[] Read(string path)
    {
        string name = Path.GetFileName(path);
        if (files.TryGetValue(name, out var cached))
            return cached;

        byte[]? loaded = ExternalReader?.Invoke(name);
        if (loaded == null)
            throw new KeyNotFoundException($"IPAdic file '{name}' is not installed.");

        validate(name, loaded);
        files[name] = loaded;
        return loaded;
    }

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
