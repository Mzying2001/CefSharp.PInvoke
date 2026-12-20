using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace CefSharp.PInvoke.ContractExtractor
{
    internal static class MemberLinks
    {
        private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields()
            .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null)!)
            .ToDictionary(c => c.Value);

        internal static IEnumerable<int> Calls(byte[] il)
        {
            for (int i = 0; i < il.Length;)
            {
                int code = il[i++];
                if (code == 254) { code = 0xfe00 | il[i++]; }
                var operand = Codes[(short)code].OperandType;
                if (operand == OperandType.InlineMethod) { yield return BitConverter.ToInt32(il, i); }
                i += operand switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                    _ => 4
                };
            }
        }

        private static string? Classify(MethodInfo method)
        {
            var il = method.GetMethodBody()?.GetILAsByteArray();
            if (il is [0x2a]) { return "empty"; }
            if (il is [0x14 or 0x16, 0x2a]) { return "default"; }
            if (il is [0x73, _, _, _, _, 0x7a] or [0x72, _, _, _, _, 0x73, _, _, _, _, 0x7a])
            {
                var constructor = method.Module.ResolveMethod(BitConverter.ToInt32(il, il.Length - 5));
                return constructor?.DeclaringType?.FullName;
            }
            return null;
        }

        internal static void Write(string folder, string output)
        {
            var links = new List<object>();
            var names = new SignatureNames();
            using var common = new PEReader(File.OpenRead(Path.Combine(folder, "CefSharp.dll")));
            var contracts = common.GetMetadataReader();
            foreach (string file in new[] { "CefSharp", "CefSharp.Core", "CefSharp.Core.Runtime", "CefSharp.OffScreen" })
            {
                string path = Path.GetFullPath(Path.Combine(folder, file + ".dll"));
                if (!File.Exists(path)) { continue; }
                var assembly = Assembly.LoadFrom(path);
                using var pe = new PEReader(File.OpenRead(path));
                var reader = pe.GetMetadataReader();
                foreach (var handle in reader.MethodDefinitions)
                {
                    var method = reader.GetMethodDefinition(handle);
                    if (method.RelativeVirtualAddress == 0) { continue; }
                    string owner = names.GetTypeFromDefinition(reader, method.GetDeclaringType(), 0);
                    string caller = $"{file}/{owner}::{reader.GetString(method.Name)}/{SignatureNames.Token(handle)}";
                    foreach (int token in Calls(pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!))
                    {
                        EntityHandle target = MetadataTokens.EntityHandle(token);
                        if (target.Kind == HandleKind.MethodSpecification)
                        {
                            target = reader.GetMethodSpecification((MethodSpecificationHandle)target).Method;
                        }
                        if (target.Kind != HandleKind.MemberReference) { continue; }
                        var reference = reader.GetMemberReference((MemberReferenceHandle)target);
                        if (reference.Parent.Kind != HandleKind.TypeReference) { continue; }
                        var type = names.GetTypeFromReference(reader, (TypeReferenceHandle)reference.Parent, 0);
                        if (!type.StartsWith("[CefSharp", StringComparison.Ordinal)) { continue; }
                        links.Add(new { caller, type, name = reader.GetString(reference.Name),
                            signature = SignatureNames.Format(reference.DecodeMethodSignature(names, null)) });
                    }
                }

                if (file == "CefSharp.Core") { continue; }
                foreach (var type in assembly.GetTypes().Where(t => t.IsClass && !t.ContainsGenericParameters))
                {
                    foreach (var contract in type.GetInterfaces().Where(t => t.Assembly.GetName().Name == "CefSharp"))
                    {
                        var map = type.GetInterfaceMap(contract);
                        for (int i = 0; i < map.InterfaceMethods.Length; i++)
                        {
                            var target = map.TargetMethods[i];
                            var declaration = map.InterfaceMethods[i];
                            var definition = contracts.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.Handle(declaration.MetadataToken));
                            links.Add(new { type = contract.FullName, name = declaration.Name,
                                signature = SignatureNames.Format(definition.DecodeSignature(names, null)),
                                behavior = file == "CefSharp.Core.Runtime" ? Classify(target) : null,
                                implementation = $"{file}/{target.DeclaringType}::{target.Name}/0x{target.MetadataToken:x8}" });
                        }
                    }
                }
            }
            File.WriteAllText(output, JsonSerializer.Serialize(links));
        }
    }
}
