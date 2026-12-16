using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace CefSharp.PInvoke.ContractExtractor
{
    internal static class PackageSurface
    {
        // Decode signatures instead of comparing metadata tokens, which change between builds.
        internal static void Extract(string directory, bool offScreen = false)
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.dll"))
            {
                using var stream = File.OpenRead(file);
                using var pe = new PEReader(stream);
                var reader = pe.GetMetadataReader();
                var names = new SignatureNames();
                var assembly = reader.GetAssemblyDefinition();
                var identity = assembly.GetAssemblyName();
                var flags = pe.PEHeaders.CorHeader!.Flags;
                if (identity.Name != Path.GetFileNameWithoutExtension(file) || !flags.HasFlag(CorFlags.ILOnly) ||
                    (identity.GetPublicKey()?.Length > 0 && !flags.HasFlag(CorFlags.StrongNameSigned)))
                {
                    throw new InvalidDataException($"Invalid managed package asset {file}: {identity}, {flags}");
                }

                var surface = new SortedSet<string>(StringComparer.Ordinal) { $"assembly {identity.FullName}" };
                foreach (var reference in reader.AssemblyReferences)
                {
                    var target = reader.GetAssemblyReference(reference).GetAssemblyName();
                    if (offScreen)
                    {
                        surface.Add($"dependency {target.Name}");
                    }
                    if (target.Name!.StartsWith("CefSharp", StringComparison.Ordinal))
                    {
                        surface.Add($"reference {target.FullName}");
                    }
                }
                foreach (var handle in reader.TypeDefinitions)
                {
                    var type = reader.GetTypeDefinition(handle);
                    var name = names.GetTypeFromDefinition(reader, handle, 0);
                    if (name == "Backend.Ipc.RendererReadyMessage")
                    {
                        var field = type.GetFields().Select(reader.GetFieldDefinition).Single(f => reader.GetString(f.Name) == "Version");
                        var value = reader.GetConstant(field.GetDefaultValue());
                        surface.Add($"protocol {reader.GetBlobReader(value.Value).ReadInt32()}");
                    }
                    if ((type.Attributes & TypeAttributes.VisibilityMask) is not (TypeAttributes.Public or TypeAttributes.NestedPublic))
                    {
                        continue;
                    }
                    surface.Add($"type {name} {type.Attributes}");
                    if (offScreen)
                    {
                        foreach (var implementation in type.GetInterfaceImplementations())
                        {
                            var target = reader.GetInterfaceImplementation(implementation).Interface;
                            var contract = target.Kind switch
                            {
                                HandleKind.TypeDefinition => names.GetTypeFromDefinition(reader, (TypeDefinitionHandle)target, 0),
                                HandleKind.TypeReference => names.GetTypeFromReference(reader, (TypeReferenceHandle)target, 0),
                                _ => names.GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)target, 0)
                            };
                            surface.Add($"implements {name} {contract}");
                        }
                    }
                    foreach (var method in type.GetMethods().Select(reader.GetMethodDefinition))
                    {
                        var access = method.Attributes & MethodAttributes.MemberAccessMask;
                        if (access is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem)
                        {
                            var signature = SignatureNames.Format(method.DecodeSignature(names, null));
                            surface.Add($"{name}::{reader.GetString(method.Name)} {access} {signature}");
                        }
                    }
                    foreach (var field in type.GetFields().Select(reader.GetFieldDefinition))
                    {
                        if ((field.Attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Public)
                        {
                            surface.Add($"{name}::{reader.GetString(field.Name)} {field.Attributes} {field.DecodeSignature(names, null)}");
                        }
                    }
                }
                File.WriteAllLines(Path.ChangeExtension(file, ".txt"), surface);
            }
        }
    }
}
