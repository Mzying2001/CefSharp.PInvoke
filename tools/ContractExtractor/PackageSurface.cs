using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace CefSharp.PInvoke.ContractExtractor
{
    internal static class PackageSurface
    {
        internal static SortedSet<string> Runtime(string path)
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            var names = new SignatureNames();
            var result = new SortedSet<string>(StringComparer.Ordinal);
            string Resolve(EntityHandle handle) => handle.Kind switch
            {
                HandleKind.TypeDefinition => names.GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
                HandleKind.TypeReference => names.GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
                _ => names.GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)handle, 0)
            };

            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) { continue; }
                var owner = Resolve(handle);
                result.Add($"type {owner} {type.Attributes} {Resolve(type.BaseType)}");
                foreach (var item in type.GetInterfaceImplementations())
                {
                    result.Add($"interface {owner} {Resolve(reader.GetInterfaceImplementation(item).Interface)}");
                }
                var visible = new HashSet<MethodDefinitionHandle>();
                foreach (var id in type.GetMethods())
                {
                    var method = reader.GetMethodDefinition(id);
                    var access = method.Attributes & MethodAttributes.MemberAccessMask;
                    if (access is not (MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem)) { continue; }
                    visible.Add(id);
                    var key = $"{owner}::{reader.GetString(method.Name)} {SignatureNames.Format(method.DecodeSignature(names, null))}";
                    result.Add($"method {key} {method.Attributes}");
                    foreach (var param in method.GetParameters().Select(reader.GetParameter))
                    {
                        var value = param.GetDefaultValue();
                        var data = value.IsNil ? "" : Convert.ToHexString(reader.GetBlobBytes(reader.GetConstant(value).Value));
                        if (param.Attributes != 0 || !value.IsNil)
                        {
                            result.Add($"param {key} {param.SequenceNumber} {param.Attributes} {data}");
                        }
                    }
                }
                foreach (var property in type.GetProperties().Select(reader.GetPropertyDefinition))
                {
                    var access = property.GetAccessors();
                    var get = visible.Contains(access.Getter);
                    var set = visible.Contains(access.Setter);
                    if (get || set)
                    {
                        result.Add($"property {owner}::{reader.GetString(property.Name)} {SignatureNames.Format(property.DecodeSignature(names, null))} {get} {set}");
                    }
                }
                foreach (var field in type.GetFields().Select(reader.GetFieldDefinition))
                {
                    if ((field.Attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem)
                    {
                        result.Add($"field {owner}::{reader.GetString(field.Name)} {field.Attributes} {field.DecodeSignature(names, null)}");
                    }
                }
            }
            return result;
        }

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
