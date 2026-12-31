using System.Runtime.InteropServices;

internal static class IconGroup
{
    // Both pinned launchers have one application group per language, with no shared icons.
    public static void Replace(string path, Dictionary<Resource, byte[]> template, Dictionary<Resource, byte[]?> changes)
    {
        var icon = File.ReadAllBytes(path);
        if (icon.Length < 6 || BitConverter.ToUInt32(icon) != 0x10000)
            throw new InvalidDataException($"Invalid ApplicationIcon: {path}");
        var count = BitConverter.ToUInt16(icon, 4);
        if (count == 0 || 6 + 16 * count > icon.Length)
            throw new InvalidDataException($"Invalid icon directory: {path}");

        var groups = template.Keys.Where(k => k.Type == 14).ToArray();
        if (groups.Length == 0) throw new InvalidDataException("Missing launcher icon group.");
        foreach (var group in groups)
        {
            var previous = template[group];
            var available = new Queue<ushort>();
            for (int i = 0; i < BitConverter.ToUInt16(previous, 4); i++)
            {
                var id = BitConverter.ToUInt16(previous, 18 + 14 * i);
                available.Enqueue(id);
                changes[new(3, id, group.Language)] = null;
            }
            var directory = new byte[6 + 14 * count];
            Array.Copy(icon, directory, 6);
            int next = 1;
            for (int i = 0; i < count; i++)
            {
                var entry = icon.AsSpan(6 + 16 * i, 16);
                int size = BitConverter.ToInt32(entry[8..]);
                int offset = BitConverter.ToInt32(entry[12..]);
                if (size < 40 || offset < 6 + 16 * count || offset > icon.Length - size)
                    throw new InvalidDataException($"Invalid icon image {i}: {path}");
                var image = icon.AsSpan(offset, size).ToArray();
                var handle = CreateIconFromResourceEx(image, size, true, 0x30000, 0, 0, 0);
                if (handle == 0) throw new InvalidDataException($"Invalid icon image {i}: {path}");
                DestroyIcon(handle);

                if (!available.TryDequeue(out var id))
                {
                    while (template.ContainsKey(new(3, next, group.Language))) next++;
                    id = checked((ushort)next++);
                }
                changes[new(3, id, group.Language)] = image;
                entry[..12].CopyTo(directory.AsSpan(6 + 14 * i));
                BitConverter.TryWriteBytes(directory.AsSpan(18 + 14 * i), id);
            }
            changes[group] = directory;
        }
    }

    [DllImport("user32")]
    private static extern nint CreateIconFromResourceEx(byte[] data, int size, bool icon, int version, int width, int height, int flags);

    [DllImport("user32")]
    private static extern bool DestroyIcon(nint handle);
}
