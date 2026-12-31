using System.ComponentModel;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

internal readonly record struct Resource(int Type, int Id, ushort Language);

internal static class Resources
{
    // Read the original PE directly so Windows cannot substitute a localized MUI resource.
    public static Dictionary<Resource, byte[]> Read(string path)
    {
        using var reader = new PEReader(File.OpenRead(path));
        var directory = reader.PEHeaders.PEHeader!.ResourceTableDirectory;
        var result = new Dictionary<Resource, byte[]>();
        if (directory.Size == 0) return result;
        var tree = reader.GetSectionData(directory.RelativeVirtualAddress).GetReader(0, directory.Size);

        IEnumerable<(int Id, int Offset)> Entries(int position)
        {
            var cursor = tree;
            cursor.Offset = position + 12;
            int named = cursor.ReadUInt16();
            int count = cursor.ReadUInt16();
            cursor.Offset += named * 8;
            for (int i = 0; i < count; i++)
            {
                yield return (cursor.ReadInt32(), cursor.ReadInt32() & int.MaxValue);
            }
        }

        foreach (var (type, names) in Entries(0))
        {
            if (type is not (3 or 14 or 16)) continue;
            foreach (var (id, languages) in Entries(names))
            {
                foreach (var (language, entry) in Entries(languages))
                {
                    tree.Offset = entry;
                    var data = reader.GetSectionData(tree.ReadInt32());
                    result.Add(new(type, id, checked((ushort)language)), data.GetReader().ReadBytes(tree.ReadInt32()));
                }
            }
        }
        return result;
    }

    public static void Apply(string path, Dictionary<Resource, byte[]?> changes)
    {
        var fullPath = path.StartsWith(@"\\?\") ? path : path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var handle = BeginUpdateResourceW(fullPath, false);
        if (handle == 0) throw new Win32Exception();
        var commit = false;
        try
        {
            foreach (var (key, data) in changes)
            {
                if (!UpdateResourceW(handle, key.Type, key.Id, key.Language, data, data?.Length ?? 0))
                {
                    var error = new Win32Exception();
                    throw new InvalidDataException($"Cannot update {key}: {error.Message} ({error.NativeErrorCode})", error);
                }
            }
            commit = true;
        }
        finally
        {
            if (!EndUpdateResourceW(handle, !commit) && commit) throw new Win32Exception();
        }
        var actual = Read(path);
        foreach (var (key, expected) in changes)
        {
            if (expected == null ? actual.ContainsKey(key) :
                !actual.TryGetValue(key, out var bytes) || !bytes.AsSpan().SequenceEqual(expected))
            {
                throw new InvalidDataException($"Resource verification failed for {key}.");
            }
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint BeginUpdateResourceW(string file, bool deleteExisting);

    [DllImport("kernel32", SetLastError = true, ExactSpelling = true)]
    private static extern bool UpdateResourceW(nint handle, nint type, nint id, ushort language, byte[]? data, int size);

    [DllImport("kernel32", SetLastError = true, ExactSpelling = true)]
    private static extern bool EndUpdateResourceW(nint handle, bool discard);
}
