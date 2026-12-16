using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace CefSharp.PInvoke.ContractExtractor
{
    internal sealed class MetadataContract
    {
        private readonly MetadataReader reader;
        private readonly SignatureNames names = new();
        private readonly bool mixedMode;

        public MetadataContract(string package, string version, string path, string role, string sha256, PEReader pe)
        {
            reader = pe.GetMetadataReader();
            var definition = reader.GetAssemblyDefinition();
            mixedMode = (pe.PEHeaders.CorHeader!.Flags & CorFlags.ILOnly) == 0;
            var asset = new
            {
                package,
                version,
                tfm = path.Contains("/native/", StringComparison.Ordinal) ? null : path.Split('/')[^2],
                rid = path.StartsWith("runtimes/", StringComparison.Ordinal) ? "win-x64" : null,
                corFlags = pe.PEHeaders.CorHeader.Flags.ToString(),
                path,
                role,
                sha256,
                assemblyFullName = definition.GetAssemblyName().FullName,
                machine = pe.PEHeaders.CoffHeader.Machine.ToString(),
                mixedMode
            };

            References = new
            {
                asset,
                friends = definition.GetCustomAttributes().Select(reader.GetCustomAttribute)
                    .Where(attribute => AttributeName(attribute) == "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
                    .Select(attribute => Friend(attribute.Value)).ToArray(),
                assemblyRefs = reader.AssemblyReferences.Select(handle => new
                {
                    token = SignatureNames.Token(handle),
                    fullName = reader.GetAssemblyReference(handle).GetAssemblyName().FullName
                }).ToArray(),
                typeRefs = reader.TypeReferences.Select(handle => new
                {
                    token = SignatureNames.Token(handle),
                    name = names.GetTypeFromReference(reader, handle, 0),
                    scope = SignatureNames.Token(reader.GetTypeReference(handle).ResolutionScope)
                }).ToArray(),
                memberRefs = reader.MemberReferences.Select(handle =>
                {
                    var member = reader.GetMemberReference(handle);
                    return new
                    {
                        token = SignatureNames.Token(handle),
                        parent = SignatureNames.Token(member.Parent),
                        name = reader.GetString(member.Name),
                        signature = Signature(member.Signature, () => member.GetKind() == MemberReferenceKind.Method
                            ? SignatureNames.Format(member.DecodeMethodSignature(names, null))
                            : member.DecodeFieldSignature(names, null))
                    };
                }).ToArray(),
                typeSpecs = Rows(TableIndex.TypeSpec).Select(row =>
                {
                    var handle = MetadataTokens.TypeSpecificationHandle(row);
                    var spec = reader.GetTypeSpecification(handle);
                    return new
                    {
                        token = SignatureNames.Token(handle),
                        signature = Signature(spec.Signature, () => spec.DecodeSignature(names, null))
                    };
                }).ToArray(),
                methodSpecs = Rows(TableIndex.MethodSpec).Select(row =>
                {
                    var handle = MetadataTokens.MethodSpecificationHandle(row);
                    var spec = reader.GetMethodSpecification(handle);
                    return new
                    {
                        token = SignatureNames.Token(handle),
                        method = SignatureNames.Token(spec.Method),
                        signature = Signature(spec.Signature, () => string.Join(", ", spec.DecodeSignature(names, null)))
                    };
                }).ToArray()
            };

            Api = new
            {
                asset,
                exportedTypes = reader.ExportedTypes.Select(handle =>
                {
                    var type = reader.GetExportedType(handle);
                    return new
                    {
                        token = SignatureNames.Token(handle),
                        @namespace = reader.GetString(type.Namespace),
                        name = reader.GetString(type.Name),
                        flags = type.Attributes.ToString(),
                        forwarded = type.IsForwarder,
                        implementation = SignatureNames.Token(type.Implementation)
                    };
                }).ToArray(),
                types = reader.TypeDefinitions.Select(ReadType).ToArray()
            };
        }

        public object References { get; }
        public object Api { get; }

        private IEnumerable<int> Rows(TableIndex table) => Enumerable.Range(1, reader.GetTableRowCount(table));

        private object ReadType(TypeDefinitionHandle handle)
        {
            var type = reader.GetTypeDefinition(handle);
            var visible = IsVisible(handle);
            return new
            {
                token = SignatureNames.Token(handle),
                name = names.GetTypeFromDefinition(reader, handle, 0),
                visible,
                flags = type.Attributes.ToString(),
                baseType = SignatureNames.Token(type.BaseType),
                interfaces = type.GetInterfaceImplementations().Select(reader.GetInterfaceImplementation)
                    .Select(implementation => SignatureNames.Token(implementation.Interface)).ToArray(),
                genericParameters = GenericParameters(type.GetGenericParameters()),
                methods = type.GetMethods().Select(methodHandle =>
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    return new
                    {
                        token = SignatureNames.Token(methodHandle),
                        name = reader.GetString(method.Name),
                        visible = visible && IsVisible(method.Attributes),
                        flags = method.Attributes.ToString(),
                        implementationFlags = method.ImplAttributes.ToString(),
                        signature = Signature(method.Signature, () => SignatureNames.Format(method.DecodeSignature(names, null))),
                        genericParameters = GenericParameters(method.GetGenericParameters()),
                        parameters = method.GetParameters().Select(reader.GetParameter).Select(parameter => new
                        {
                            name = reader.GetString(parameter.Name),
                            sequence = parameter.SequenceNumber,
                            flags = parameter.Attributes.ToString(),
                            defaultValue = DefaultValue(parameter.GetDefaultValue())
                        }).ToArray()
                    };
                }).ToArray(),
                fields = type.GetFields().Select(fieldHandle =>
                {
                    var field = reader.GetFieldDefinition(fieldHandle);
                    return new
                    {
                        token = SignatureNames.Token(fieldHandle),
                        name = reader.GetString(field.Name),
                        visible = visible && (field.Attributes & FieldAttributes.FieldAccessMask)
                            is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem,
                        flags = field.Attributes.ToString(),
                        signature = Signature(field.Signature, () => field.DecodeSignature(names, null)),
                        defaultValue = DefaultValue(field.GetDefaultValue())
                    };
                }).ToArray(),
                properties = type.GetProperties().Select(propertyHandle =>
                {
                    var property = reader.GetPropertyDefinition(propertyHandle);
                    var accessors = property.GetAccessors();
                    return new
                    {
                        token = SignatureNames.Token(propertyHandle),
                        name = reader.GetString(property.Name),
                        visible = visible && IsAnyVisible(accessors.Others, accessors.Getter, accessors.Setter),
                        flags = property.Attributes.ToString(),
                        signature = Signature(property.Signature, () => SignatureNames.Format(property.DecodeSignature(names, null))),
                        defaultValue = DefaultValue(property.GetDefaultValue()),
                        getter = SignatureNames.Token(accessors.Getter),
                        setter = SignatureNames.Token(accessors.Setter),
                        others = accessors.Others.Select(method => SignatureNames.Token(method)).ToArray()
                    };
                }).ToArray(),
                events = type.GetEvents().Select(eventHandle =>
                {
                    var @event = reader.GetEventDefinition(eventHandle);
                    var accessors = @event.GetAccessors();
                    return new
                    {
                        token = SignatureNames.Token(eventHandle),
                        name = reader.GetString(@event.Name),
                        visible = visible && IsAnyVisible(accessors.Others, accessors.Adder, accessors.Remover, accessors.Raiser),
                        flags = @event.Attributes.ToString(),
                        type = SignatureNames.Token(@event.Type),
                        adder = SignatureNames.Token(accessors.Adder),
                        remover = SignatureNames.Token(accessors.Remover),
                        raiser = SignatureNames.Token(accessors.Raiser),
                        others = accessors.Others.Select(method => SignatureNames.Token(method)).ToArray()
                    };
                }).ToArray()
            };
        }

        private bool IsVisible(TypeDefinitionHandle handle)
        {
            var type = reader.GetTypeDefinition(handle);
            var visibility = type.Attributes & TypeAttributes.VisibilityMask;
            return visibility == TypeAttributes.Public ||
                (visibility is TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem &&
                 IsVisible(type.GetDeclaringType()));
        }

        private static bool IsVisible(MethodAttributes attributes) =>
            (attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

        private bool IsAnyVisible(IEnumerable<MethodDefinitionHandle> others, params MethodDefinitionHandle[] accessors) =>
            accessors.Concat(others).Any(method => !method.IsNil && IsVisible(reader.GetMethodDefinition(method).Attributes));

        private object[] GenericParameters(GenericParameterHandleCollection parameters) =>
            parameters.Select(reader.GetGenericParameter).Select(parameter => (object)new
            {
                name = reader.GetString(parameter.Name),
                index = parameter.Index,
                flags = parameter.Attributes.ToString(),
                constraints = parameter.GetConstraints().Select(reader.GetGenericParameterConstraint)
                    .Select(constraint => SignatureNames.Token(constraint.Type)).ToArray()
            }).ToArray();

        private object? DefaultValue(ConstantHandle handle)
        {
            if (handle.IsNil)
            {
                return null;
            }

            var constant = reader.GetConstant(handle);
            return new { type = constant.TypeCode.ToString(), hex = Hex(constant.Value) };
        }

        private object Signature(BlobHandle blob, Func<string> decode)
        {
            string? display = null;
            string? note = null;
            try
            {
                display = decode();
                if (mixedMode && (display.Contains("modreq(", StringComparison.Ordinal) ||
                    display.Contains("modopt(", StringComparison.Ordinal) || display.Contains("fnptr ", StringComparison.Ordinal) ||
                    display.Contains("std.", StringComparison.Ordinal)))
                {
                    note = "Review C# representability";
                }
            }
            catch (BadImageFormatException)
            {
                note = "Signature could not be decoded";
            }

            return new { hex = Hex(blob), display, note };
        }

        private string Hex(BlobHandle blob) => Convert.ToHexString(reader.GetBlobBytes(blob)).ToLowerInvariant();

        private string? AttributeName(CustomAttribute attribute)
        {
            var constructor = attribute.Constructor;
            var type = constructor.Kind switch
            {
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                _ => default(EntityHandle)
            };
            return type.Kind switch
            {
                HandleKind.TypeReference => names.GetTypeFromReference(reader, (TypeReferenceHandle)type, 0).Split(']')[^1],
                HandleKind.TypeDefinition => names.GetTypeFromDefinition(reader, (TypeDefinitionHandle)type, 0),
                _ => null
            };
        }

        private string Friend(BlobHandle handle)
        {
            var blob = reader.GetBlobReader(handle);
            if (blob.ReadUInt16() != 1)
            {
                throw new BadImageFormatException("Invalid InternalsVisibleTo attribute.");
            }

            return blob.ReadSerializedString() ?? throw new BadImageFormatException("Empty InternalsVisibleTo attribute.");
        }
    }
}
