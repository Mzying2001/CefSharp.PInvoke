using System.Text;

// VERSIONINFO lengths include the header, but exclude padding before the next sibling.
internal sealed class VersionBlock(string key, ushort type, byte[] value)
{
    private static readonly Encoding Unicode = new UnicodeEncoding(false, false, true);
    public string Key { get; } = key;
    public byte[] Value { get; } = value;
    public List<VersionBlock> Children { get; } = new();
    public IEnumerable<VersionBlock> Tables => Children.Where(c => c.Key == "StringFileInfo").SelectMany(c => c.Children);

    public string? Get(string name)
    {
        var field = Children.FirstOrDefault(c => c.Key == name);
        return field == null ? null : Unicode.GetString(field.Value).TrimEnd('\0');
    }

    public void Set(string name, string text)
    {
        Children.RemoveAll(c => c.Key == name);
        Children.Add(new VersionBlock(name, 1, Unicode.GetBytes(text + '\0')));
    }

    public static VersionBlock Parse(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        var root = Read(reader, data.Length, 0);
        if (root.Key != "VS_VERSION_INFO" || (root.Value.Length != 0 &&
            (root.Value.Length != 52 || BitConverter.ToUInt32(root.Value) != 0xfeef04bd)))
        {
            throw new InvalidDataException("Invalid VS_FIXEDFILEINFO.");
        }
        return root;
    }

    private static long Align(long position) => (position + 3) & ~3L;

    private static VersionBlock Read(BinaryReader reader, long limit, int depth)
    {
        var stream = reader.BaseStream;
        var end = stream.Position + reader.ReadUInt16();
        int length = reader.ReadUInt16();
        var type = reader.ReadUInt16();
        if (type == 1) length *= 2;
        if (end > limit || depth > 16) throw new InvalidDataException("Invalid version block.");
        var key = new StringBuilder();
        while (true)
        {
            if (stream.Position + 2 > end) throw new InvalidDataException("Invalid version key.");
            var c = reader.ReadUInt16();
            if (c == 0) break;
            key.Append((char)c);
        }
        if (length > 0) stream.Position = Align(stream.Position);
        if (stream.Position + length > end) throw new InvalidDataException("Invalid version value.");
        var block = new VersionBlock(key.ToString(), type, reader.ReadBytes(length));
        while (Align(stream.Position) < end)
        {
            stream.Position = Align(stream.Position);
            block.Children.Add(Read(reader, end, depth + 1));
        }
        stream.Position = end;
        return block;
    }

    public byte[] Encode()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        Write(writer);
        return stream.ToArray();
    }

    private void Write(BinaryWriter writer)
    {
        var stream = writer.BaseStream;
        var start = stream.Position;
        writer.Write((ushort)0);
        writer.Write(checked((ushort)(type == 1 ? Value.Length / 2 : Value.Length)));
        writer.Write(type);
        writer.Write(Unicode.GetBytes(Key + '\0'));
        if (Value.Length > 0) stream.Position = Align(stream.Position);
        writer.Write(Value);
        foreach (var child in Children)
        {
            stream.Position = Align(stream.Position);
            child.Write(writer);
        }
        var end = stream.Position;
        stream.Position = start;
        writer.Write(checked((ushort)(end - start)));
        stream.Position = end;
    }
}
