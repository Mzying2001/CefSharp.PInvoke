using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace CefSharp.PInvoke.PackageGuard
{
    internal static class Program
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static readonly HashSet<string> Official = new HashSet<string>(Names)
        {
            "CefSharp.Common", "CefSharp.Wpf", "CefSharp.WinForms", "CefSharp.OffScreen",
            "CefSharp.Common.NETCore", "CefSharp.Wpf.NETCore", "CefSharp.WinForms.NETCore", "CefSharp.OffScreen.NETCore"
        };
        private static readonly HashSet<string> Reserved = new HashSet<string>(Names)
        {
            "CefSharp.dll", "CefSharp.Core.dll", "CefSharp.Core.Runtime.dll", "CefSharp.OffScreen.Portable.dll",
            "CefSharp.Wpf.dll", "CefSharp.WinForms.dll", "CefSharp.OffScreen.dll", "ijwhost.dll",
            "CefSharp.BrowserSubprocess.exe", "CefSharp.BrowserSubprocess.Core.dll", "CefSharp.BrowserSubprocess.dll",
            "CefSharp.Common.props", "CefSharp.Common.targets", "CefSharp.Native.props", "CefSharp.AfterBuild.targets", "libcef.dll", "libcef.so", "Chromium Embedded Framework",
            "Backend.Subprocess", "Backend.Subprocess.dll", "Backend.Subprocess.exe", "Backend.Cef.dll",
            "Backend.Cef.Interop.dll", "Backend.Platform.dll", "Backend.Renderer.dll", "Backend.Ipc.dll"
        };

        private static IEnumerable<string> Keys(JsonElement element, string field)
        {
            if (element.TryGetProperty(field, out var values))
            {
                foreach (var item in values.EnumerateObject()) { yield return item.Name; }
            }
        }

        private static int Main(string[] args)
        {
            try
            {
                using var stream = File.OpenRead(args[0]);
                using var document = JsonDocument.Parse(stream);
                return Validate(document.RootElement, args[1], args[2], args[3], args[4]);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"CefSharp.PInvoke : error CSPINVOKE002: Cannot verify package assets in {args[0]}. {error.Message}");
                return 1;
            }
        }

        private static int Validate(JsonElement root, string tfm, string moniker, string rid, string outputType)
        {
            var targets = root.GetProperty("targets");
            var project = root.GetProperty("project");
            var frameworks = project.GetProperty("frameworks");
            if (!frameworks.TryGetProperty(tfm, out _))
            {
                tfm = frameworks.EnumerateObject().Single(f => f.Value.TryGetProperty("targetAlias", out var alias)
                    && Names.Equals(alias.GetString(), tfm)).Name;
            }
            string suffix = string.IsNullOrEmpty(rid) ? string.Empty : "/" + rid;
            if (!targets.TryGetProperty(tfm + suffix, out var target))
            {
                target = targets.GetProperty(moniker + suffix);
            }
            var packages = target.EnumerateObject().ToDictionary(p => p.Name.Split('/')[0], Names);
            var framework = frameworks.GetProperty(tfm);
            var app = project.GetProperty("restore").GetProperty("projectName").GetString();
            var paths = new Dictionary<string, string>(Names);
            var queue = new Queue<(string Id, string Parent)>();
            foreach (string id in Keys(framework, "dependencies")) { queue.Enqueue((id, app!)); }
            // Project references have no direct PackageReference in the root framework.
            foreach (var pair in packages.Where(p => p.Value.Value.GetProperty("type").GetString() == "project"))
            {
                queue.Enqueue((pair.Key, app!));
            }
            while (queue.TryDequeue(out var item))
            {
                if (!packages.TryGetValue(item.Id, out var node) || paths.ContainsKey(item.Id)) { continue; }
                string path = $"{item.Parent} -> {node.Name}";
                paths.Add(item.Id, path);
                foreach (var id in Keys(node.Value, "dependencies")) { queue.Enqueue((id, path)); }
            }

            var owners = rid is "win-x64" or ""
                ? new HashSet<string>(Names)
                {
                    "CefSharp.PInvoke.Common", "CefSharp.PInvoke.Runtime", "CefSharp.PInvoke.Wpf",
                    "CefSharp.PInvoke.WinForms", "CefSharp.PInvoke.OffScreen", "CefSharp.PInvoke.Native.win-x64"
                }
                : new HashSet<string>(Names) { $"CefSharp.PInvoke.OffScreen.Portable.{rid}" };
            var errors = 0;
            if (outputType is "Exe" or "WinExe" && packages.TryGetValue("CefSharp.PInvoke.Common", out var common))
            {
                string version = common.Name.Split('/')[1];
                string expected = $"CefSharp.PInvoke.Native.{rid}/{version}";
                var native = packages.Where(p => p.Key.StartsWith("CefSharp.PInvoke.Native.", StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Value.Name).ToArray();
                if (native.Length != 1 || !Names.Equals(native[0], expected) ||
                    packages.Any(p => owners.Contains(p.Key) && !Names.Equals(p.Value.Name.Split('/')[1], version)))
                {
                    Console.Error.WriteLine($"CefSharp.PInvoke : error CSPINVOKE001: {app} requires exactly one {expected} " +
                        $"and matching managed packages. Found [{string.Join(", ", native)}].");
                    errors++;
                }
            }
            foreach (var (id, node) in packages)
            {
                if (owners.Contains(id) || node.Value.GetProperty("type").GetString() != "package") { continue; }
                bool legacy = Official.Contains(id) || Names.Equals(id, "chromiumembeddedframework.runtime") || id.StartsWith("Team.CefSharp.PInvoke.", StringComparison.OrdinalIgnoreCase)
                    || id.StartsWith("chromiumembeddedframework.runtime.", StringComparison.OrdinalIgnoreCase);
                var files = new[] { "compile", "runtime", "native", "build", "contentFiles" }
                    .SelectMany(field => Keys(node.Value, field)).Where(IsReserved).ToList();
                if (legacy)
                {
                    // Older targets copy files outside NuGet's selected runtime group.
                    var library = root.GetProperty("libraries").GetProperty(node.Name);
                    files.AddRange(Keys(node.Value, "build"));
                    files.AddRange(library.GetProperty("files").EnumerateArray().Select(f => f.GetString()!)
                        .Where(f => IsReserved(f) && !f.StartsWith("CefSharp/arm64/", StringComparison.OrdinalIgnoreCase)
                            && !f.StartsWith("CefSharp/x86/", StringComparison.OrdinalIgnoreCase)));
                }
                if (!legacy && files.Count == 0) { continue; }
                string chain = paths.GetValueOrDefault(id, node.Name);
                string conflicts = string.Join(", ", files.Distinct(Names).OrderByDescending(f =>
                    Names.Equals(Path.GetFileName(f), "CefSharp.Core.Runtime.dll")).Take(8));
                Console.Error.WriteLine($"CefSharp.PInvoke : error CSPINVOKE001: {chain} conflicts with the {tfm}/{rid} deployment. " +
                    $"Files: {(files.Count == 0 ? "package-provided CEF runtime" : conflicts)}. " +
                    "Remove the competing provider or rebuild the referring dependency against the matching CefSharp.PInvoke entry.");
                errors++;
            }
            return errors == 0 ? 0 : 1;
        }

        private static bool IsReserved(string path) => Reserved.Contains(Path.GetFileName(path));
    }
}
