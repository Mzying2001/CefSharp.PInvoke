using System;
using System.Collections.Generic;
using System.Linq;

internal static class WindowsTestBrowserSettings
{
    // Fresh profiles can trigger a Windows password probe. https://issues.chromium.org/issues/541310282
    private const string Features = "AutofillAiWalletPrivatePasses,AutofillAmbientAutofill";
    private const string Key = "disable-features";

    private static string Merge(string? existing) =>
        string.Join(",", (existing ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Union(Features.Split(','), StringComparer.Ordinal));

    internal static void Apply(IDictionary<string, string> switches)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        switches.TryGetValue(Key, out var existing);
        switches[Key] = Merge(existing);
    }

    internal static IReadOnlyDictionary<string, string?>? BackendSwitches =>
        OperatingSystem.IsWindows() ? new Dictionary<string, string?> { [Key] = Features } : null;

    internal static string[] ImplicitArguments(string[] args)
    {
        const string prefix = "--" + Key + "=";
        var existing = args.Where(a => a.StartsWith(prefix, StringComparison.Ordinal));
        var merged = Merge(string.Join(",", existing.Select(a => a[prefix.Length..])));
        return args.Where(a => !a.StartsWith(prefix, StringComparison.Ordinal)).Append(prefix + merged).ToArray();
    }
}
