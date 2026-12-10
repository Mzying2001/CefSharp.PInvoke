using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace CefSharp.PInvoke.ContractExtractor
{
    internal sealed class SignatureNames : ISignatureTypeProvider<string, object?>
    {
        public string GetArrayType(string elementType, ArrayShape shape) =>
            $"{elementType}[rank={shape.Rank};sizes={string.Join(",", shape.Sizes)};lowerBounds={string.Join(",", shape.LowerBounds)}]";

        public string GetByReferenceType(string elementType) => $"{elementType}&";

        public string GetFunctionPointerType(MethodSignature<string> signature) => $"fnptr {Format(signature)}";

        public string GetGenericInstantiation(string type, ImmutableArray<string> arguments) =>
            $"{type}<{string.Join(", ", arguments)}>";

        public string GetGenericMethodParameter(object? context, int index) => $"!!{index}";

        public string GetGenericTypeParameter(object? context, int index) => $"!{index}";

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
            $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";

        public string GetPinnedType(string elementType) => $"{elementType} pinned";

        public string GetPointerType(string elementType) => $"{elementType}*";

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSZArrayType(string elementType) => $"{elementType}[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte kind)
        {
            var type = reader.GetTypeDefinition(handle);
            return type.IsNested
                ? $"{GetTypeFromDefinition(reader, type.GetDeclaringType(), kind)}+{reader.GetString(type.Name)}"
                : QualifiedName(reader.GetString(type.Namespace), reader.GetString(type.Name));
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte kind)
        {
            var type = reader.GetTypeReference(handle);
            if (type.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                return $"{GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, kind)}+{reader.GetString(type.Name)}";
            }

            var name = QualifiedName(reader.GetString(type.Namespace), reader.GetString(type.Name));
            return type.ResolutionScope.Kind == HandleKind.AssemblyReference
                ? $"[{reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name)}]{name}"
                : name;
        }

        public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte kind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, context);

        public static string Format(MethodSignature<string> signature)
        {
            var parameters = signature.ParameterTypes.ToList();
            if (signature.RequiredParameterCount < parameters.Count)
            {
                parameters.Insert(signature.RequiredParameterCount, "...");
            }

            return $"{signature.Header.RawValue:x2} {signature.ReturnType} ({string.Join(", ", parameters)})" +
                $" genericArity={signature.GenericParameterCount}";
        }

        public static string? Token(EntityHandle handle) =>
            handle.IsNil ? null : $"0x{MetadataTokens.GetToken(handle):x8}";

        private static string QualifiedName(string @namespace, string name) =>
            @namespace.Length == 0 ? name : $"{@namespace}.{name}";
    }
}
