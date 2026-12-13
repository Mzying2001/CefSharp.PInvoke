using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace CefSharp.PInvoke.ContractExtractor
{
    internal static class Program
    {
        public static int Main(string[] args)
        {
            if (args is ["--surface", var directory])
            {
                PackageSurface.Extract(directory);
                return 0;
            }

            if (args.Length != 3)
            {
                Console.Error.WriteLine("Usage: ContractExtractor <versions.lock.json> <NuGet package root> <output directory>");
                return 2;
            }

            using var versions = JsonDocument.Parse(File.ReadAllBytes(args[0]));
            var baselines = new List<MetadataContract>();
            foreach (var package in versions.RootElement.GetProperty("packages").EnumerateArray())
            {
                var id = package.GetProperty("id").GetString()!;
                if (!id.StartsWith("CefSharp.", StringComparison.Ordinal))
                {
                    continue;
                }

                var version = package.GetProperty("version").GetString()!;
                var idLower = id.ToLowerInvariant();
                var path = Path.Combine(args[1], idLower, version, $"{idLower}.{version}.nupkg");
                using var stream = File.OpenRead(path);
                var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                if (!hash.Equals(package.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA256 mismatch for {path}");
                }

                stream.Position = 0;
                using var archive = new ZipArchive(stream);
                foreach (var entry in archive.Entries.OrderBy(entry => entry.FullName, StringComparer.Ordinal))
                {
                    var role = GetRole(entry.FullName);
                    if (role is null)
                    {
                        continue;
                    }

                    using var asset = new MemoryStream();
                    using (var source = entry.Open())
                    {
                        source.CopyTo(asset);
                    }

                    var sha256 = Convert.ToHexString(SHA256.HashData(asset.GetBuffer().AsSpan(0, (int)asset.Length))).ToLowerInvariant();
                    asset.Position = 0;
                    using var pe = new PEReader(asset);
                    if (pe.HasMetadata && pe.GetMetadataReader().IsAssembly)
                    {
                        baselines.Add(new MetadataContract(id, entry.FullName, role, sha256, pe));
                    }
                }
            }

            if (baselines.Count == 0)
            {
                throw new InvalidDataException("No managed assemblies found in the locked CefSharp packages.");
            }

            Directory.CreateDirectory(args[2]);
            Write(Path.Combine(args[2], "assembly-refs.json"), baselines.Select(contract => contract.References));
            Write(Path.Combine(args[2], "api.json"), baselines.Select(contract => contract.Api));
            Console.WriteLine($"Extracted {baselines.Count} managed assets.");
            return 0;
        }

        private static string? GetRole(string path)
        {
            if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return path.Split('/')[0] switch
            {
                "ref" => "reference",
                "lib" => "library",
                "runtimes" or "CefSharp" => "runtime",
                _ => null
            };
        }

        private static void Write(string path, IEnumerable<object> assemblies)
        {
            // One assembly per line keeps the large metadata tables compact and diffable by asset.
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new StreamWriter(temporary))
                {
                    writer.NewLine = "\n";
                    writer.WriteLine("{\"schemaVersion\":1,\"assemblies\":[");
                    var first = true;
                    foreach (var assembly in assemblies)
                    {
                        if (!first)
                        {
                            writer.WriteLine(",");
                        }

                        writer.Write(JsonSerializer.Serialize(assembly));
                        first = false;
                    }

                    writer.WriteLine();
                    writer.WriteLine("]}");
                }

                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }
}
