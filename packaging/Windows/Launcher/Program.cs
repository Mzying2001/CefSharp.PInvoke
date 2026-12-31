using System.Reflection;
using System.Security.Cryptography;

internal static class Program
{
    private static string First(params string?[] values) =>
        values.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";

    private static void Customize(VersionBlock target, VersionBlock? source, string assembly, string name)
    {
        if (target.Value.Length != 52 || !target.Tables.Any())
            throw new InvalidDataException("Missing launcher version information.");

        string? fallback = null;
        if (source?.Value.Length == 52)
        {
            // Only the four version DWORDs belong to the application. Preserve the EXE type and flags.
            source.Value.AsSpan(8, 16).CopyTo(target.Value.AsSpan(8));
        }
        else
        {
            var version = AssemblyName.GetAssemblyName(assembly).Version!;
            fallback = version.ToString();
            Console.WriteLine($"Missing fixed file version in {assembly}. Using assembly version {fallback}.");
            foreach (int offset in new[] { 8, 16 })
            {
                BitConverter.TryWriteBytes(target.Value.AsSpan(offset), version.Major << 16 | version.Minor);
                BitConverter.TryWriteBytes(target.Value.AsSpan(offset + 4), version.Build << 16 | version.Revision);
            }
        }

        var tables = source?.Tables.ToArray() ?? [];
        foreach (var table in target.Tables)
        {
            var match = tables.FirstOrDefault(t => t.Key.Equals(table.Key, StringComparison.OrdinalIgnoreCase))
                ?? tables.FirstOrDefault(t => t.Key.StartsWith(table.Key[..4], StringComparison.OrdinalIgnoreCase))
                ?? tables.FirstOrDefault(t => t.Key.StartsWith("0000")) ?? tables.FirstOrDefault();
            string Field(string key) => First(match?.Get(key), tables.FirstOrDefault()?.Get(key));
            var product = First(Field("ProductName"), Environment.GetEnvironmentVariable("CefLauncherProduct"));
            var description = First(Field("FileDescription"), Environment.GetEnvironmentVariable("CefLauncherTitle"), product, name);
            table.Set("FileDescription", description);
            table.Set("ProductName", First(product, description));
            table.Set("OriginalFilename", name + ".exe");
            table.Set("InternalName", name);
            foreach (string key in new[] { "CompanyName", "LegalCopyright", "LegalTrademarks", "Comments" })
                table.Set(key, Field(key));
            foreach (var (key, offset) in new[] { ("FileVersion", 8), ("ProductVersion", 16) })
            {
                int Part(int index) => BitConverter.ToUInt16(target.Value, offset + index);
                table.Set(key, First(Field(key), fallback, $"{Part(2)}.{Part(0)}.{Part(6)}.{Part(4)}"));
            }
        }
    }

    private static int Main(string[] args)
    {
        var template = args[0];
        var assembly = args[1];
        var output = Path.GetFullPath(args[2]);
        var temporary = Path.Combine(Path.GetDirectoryName(output)!, Path.GetRandomFileName());
        try
        {
            if (!File.Exists(assembly)) throw new FileNotFoundException($"Build the matching application first: {assembly}");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.Copy(template, temporary);
            File.SetAttributes(temporary, FileAttributes.Normal);
            var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(temporary)));
            if (!digest.Equals(File.ReadAllText(template + ".sha256").Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected CEF launcher template hash.");

            var original = Resources.Read(temporary);
            var versions = Resources.Read(assembly).Where(p => p.Key.Type == 16)
                .ToDictionary(p => p.Key, p => VersionBlock.Parse(p.Value));
            var changes = new Dictionary<Resource, byte[]?>();
            foreach (var key in original.Keys.Where(k => k.Type == 16))
            {
                var target = VersionBlock.Parse(original[key]);
                var source = versions.OrderByDescending(p => p.Key.Language == key.Language)
                    .ThenByDescending(p => p.Key.Language == 0).ThenByDescending(p => p.Key.Id == key.Id)
                    .Select(p => p.Value).FirstOrDefault();
                Customize(target, source, assembly, Path.GetFileNameWithoutExtension(output));
                changes.Add(key, target.Encode());
            }
            if (changes.Count == 0) throw new InvalidDataException("Missing RT_VERSION.");
            var icon = Environment.GetEnvironmentVariable("CefLauncherIcon");
            if (!string.IsNullOrWhiteSpace(icon)) IconGroup.Replace(icon, original, changes);
            Resources.Apply(temporary, changes);
            if (!File.Exists(output) || !File.ReadAllBytes(output).AsSpan().SequenceEqual(File.ReadAllBytes(temporary)))
                File.Move(temporary, output, true);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"CSPINVOKE004: {template} -> {output} ({assembly}): {error.Message}");
            return 1;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
