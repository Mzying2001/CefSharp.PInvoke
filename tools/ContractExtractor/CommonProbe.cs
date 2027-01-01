using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

namespace CefSharp.PInvoke.ContractExtractor
{
    internal sealed class CommonProbe : AssemblyLoadContext
    {
        private const string Runtime = "CefSharp.Core.Runtime";
        private readonly Dictionary<string, byte[]> images = new(StringComparer.Ordinal);

        protected override Assembly? Load(AssemblyName name)
        {
            if (images.TryGetValue(name.Name!, out var bytes))
            {
                return LoadFromStream(new MemoryStream(bytes));
            }
            if (name.Name!.StartsWith("CefSharp", StringComparison.Ordinal))
            {
                throw new FileNotFoundException("Only the two managed Common implementations are allowed.", name.Name);
            }
            return null;
        }

        public int Inspect(string rid, string directory, string commit, string output)
        {
            if (rid is not ("win-x64" or "win-x86" or "win-arm64" or "linux-arm64" or "linux-x64" or "osx-arm64") ||
                rid != RuntimeInformation.RuntimeIdentifier || Environment.Version.ToString() != "8.0.34")
            {
                throw new InvalidOperationException($"Unexpected host: {RuntimeInformation.RuntimeIdentifier} {Environment.Version}");
            }

            using var versions = JsonDocument.Parse(File.ReadAllBytes("eng/pinvoke/versions.lock.json"));
            var package = versions.RootElement.GetProperty("packages").EnumerateArray()
                .Single(item => item.GetProperty("id").GetString() == "CefSharp.Common.NETCore");
            var version = package.GetProperty("version").GetString();
            foreach (var name in new[] { "CefSharp", "CefSharp.Core" })
            {
                var source = rid.StartsWith("win-", StringComparison.Ordinal) ? rid : "win-x64";
                var member = $"runtimes/{source}/lib/net6.0/{name}.dll";
                var bytes = File.ReadAllBytes(Path.Combine(directory, "CefSharp.Common.NETCore", version!, member));
                if (Digest(bytes) != package.GetProperty("ridAssets").GetProperty(source).GetProperty(member).GetString())
                {
                    throw new InvalidDataException($"Unexpected implementation: {member}");
                }
                images.Add(name, bytes);
            }

            var components = new List<object>();
            var valid = true;
            foreach (var (name, bytes) in images)
            {
                using var pe = new PEReader(new MemoryStream(bytes));
                var flags = pe.PEHeaders.CorHeader!.Flags;
                if (!flags.HasFlag(CorFlags.ILOnly))
                {
                    throw new BadImageFormatException($"Expected IL-only {name}");
                }

                var reader = pe.GetMetadataReader();
                var names = new SignatureNames();
                var imports = new List<object>();
                var initializers = new List<string>();
                var runtimeDependent = new List<string>();
                var failures = new List<object>();
                var assembly = LoadFromAssemblyName(new AssemblyName(name));
                var loaded = 0;
                foreach (var handle in reader.TypeDefinitions)
                {
                    var type = names.GetTypeFromDefinition(reader, handle, 0);
                    foreach (var methodHandle in reader.GetTypeDefinition(handle).GetMethods())
                    {
                        var method = reader.GetMethodDefinition(methodHandle);
                        var methodName = reader.GetString(method.Name);
                        if (type == "<Module>" && methodName == ".cctor")
                        {
                            initializers.Add(methodName);
                        }
                        if (method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
                        {
                            var import = method.GetImport();
                            imports.Add(new
                            {
                                type,
                                method = methodName,
                                library = reader.GetString(reader.GetModuleReference(import.Module).Name),
                                entryPoint = reader.GetString(import.Name)
                            });
                        }
                    }

                    if (type == "<Module>") { continue; }
                    try
                    {
                        assembly.ManifestModule.ResolveType(System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(handle));
                        loaded++;
                    }
                    catch (FileNotFoundException ex) when (ex.FileName?.Split(',')[0] == Runtime)
                    {
                        runtimeDependent.Add(type);
                    }
                    catch (Exception ex)
                    {
                        var category = ex switch
                        {
                            FileNotFoundException => "missingDependency",
                            PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException => "platform",
                            _ => "typeLoad"
                        };
                        failures.Add(new { type, category, error = ex.GetType().FullName, ex.Message });
                    }
                }

                valid &= failures.Count == 0 && loaded > 0;
                components.Add(new
                {
                    assembly = assembly.FullName,
                    sha256 = Digest(bytes),
                    machine = pe.PEHeaders.CoffHeader.Machine.ToString(),
                    corFlags = flags.ToString(),
                    references = assembly.GetReferencedAssemblies().Select(a => a.FullName),
                    initializers,
                    imports,
                    loaded,
                    runtimeDependent,
                    failures,
                    reuseCandidate = failures.Count == 0 && loaded > 0
                });
            }

            var report = new
            {
                commit,
                rid,
                tfm = "net8.0",
                framework = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                version,
                components,
                runtimeLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == Runtime)
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }) + "\n");
            return valid && !report.runtimeLoaded ? 0 : 1;
        }

        private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
