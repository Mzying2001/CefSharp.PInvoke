using Backend.Cef;
using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text.Json;

if (args.Length != 1)
{
    throw new ArgumentException("Usage: CoreSmoke <CEF installation directory>");
}

const string input = "CEF\0中文\U0001F600";
var runtime = CefRuntime.Load(args[0]);
if (runtime.CopyString(input) != input)
{
    throw new InvalidOperationException("CEF string round trip failed.");
}

var coreAssemblies = AssemblyLoadContext.Default.Assemblies
    .Where(assembly => assembly.GetName().Name?.StartsWith("Backend.", StringComparison.Ordinal) == true)
    .OrderBy(assembly => assembly.GetName().Name, StringComparer.Ordinal)
    .Select(assembly => new
    {
        Name = assembly.GetName().Name,
        Path = assembly.Location,
        References = assembly.GetReferencedAssemblies().Select(reference => reference.Name).Order().ToArray()
    }).ToArray();
if (coreAssemblies.Length != 2 ||
    coreAssemblies.Any(assembly => Path.GetDirectoryName(assembly.Path) != Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) ||
        assembly.References.Any(name => name?.StartsWith("CefSharp", StringComparison.OrdinalIgnoreCase) == true)))
{
    throw new InvalidOperationException("The installed backend assemblies came from an unexpected location or referenced CefSharp.");
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    runtime.LibraryPath,
    Version = runtime.Version.ToString(),
    runtime.ApiVersion,
    runtime.ApiHash,
    StringRoundTrip = true,
    Assemblies = coreAssemblies
}));
