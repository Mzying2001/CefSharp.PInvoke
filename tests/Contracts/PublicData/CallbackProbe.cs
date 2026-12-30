using System.Collections;
using System.Reflection;
using System.Text.Json;

internal static class CallbackProbe
{
    public static async Task Run(string directory, string output)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.dll")));
        var rows = new List<object>();
        void Record(MethodBase m, string scenario) => rows.Add(new
        {
            type = m.DeclaringType!.FullName, m.Name, id = $"CefSharp/0x{m.MetadataToken:x8}", scenario
        });
        foreach (var name in new[] { "CompletionCallback", "DeleteCookiesCallback", "PrintToPdfCallback", "ResolveCallback",
            "SetCookieCallback", "CookieVisitor", "NavigationEntryVisitor", "StringVisitor" })
        foreach (bool deliver in new[] { true, false })
        {
            var type = assembly.GetType("CefSharp.Task" + name, true)!;
            var ctor = type.GetConstructor(Type.EmptyTypes)!;
            using var receiver = (IDisposable)ctor.Invoke(null);
            var getter = type.GetProperty("Task")!.GetMethod!;
            var task = (Task)getter.Invoke(receiver, null)!;
            if (task.IsCompleted || getter.Invoke(receiver, null) != task) throw new InvalidDataException(name);
            if (deliver)
            {
                var entry = type.GetInterfaces().SelectMany(i => i.GetMethods()).Single(m => m.Name is "OnComplete" or "OnPdfPrintFinished" or "OnResolveCompleted" or "Visit");
                object?[] args = name switch
                {
                    "CompletionCallback" => [],
                    "DeleteCookiesCallback" => [7],
                    "PrintToPdfCallback" => ["example.pdf", true],
                    "ResolveCallback" => [Enum.ToObject(assembly.GetType("CefSharp.CefErrorCode")!, 0), new[] { "127.0.0.1" }],
                    "SetCookieCallback" => [true],
                    "CookieVisitor" => [Activator.CreateInstance(assembly.GetType("CefSharp.Cookie")!), 0, 1, false],
                    "NavigationEntryVisitor" => [null, false, 0, 1],
                    "StringVisitor" => ["页面"],
                    _ => throw new InvalidDataException(name)
                };
                entry.Invoke(receiver, args);
            }
            receiver.Dispose();
            string scenario = deliver ? "delivered" : "disposed";
            if (!deliver && name == "StringVisitor")
            {
                if (task.IsCompleted) throw new InvalidDataException(name);
                scenario = "pending at disposal";
            }
            else
            {
                await task.WaitAsync(TimeSpan.FromSeconds(3));
                var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
                bool valid = name switch
                {
                    "DeleteCookiesCallback" => Equals(result, deliver ? 7 : -1),
                    "ResolveCallback" => result.GetType().GetProperty("Result")!.GetValue(result)!.ToString() == (deliver ? "None" : "Unexpected"),
                    "CookieVisitor" or "NavigationEntryVisitor" => ((IList)result).Count == (deliver ? 1 : 0),
                    "StringVisitor" => Equals(result, "页面"),
                    _ => Equals(result, deliver)
                };
                if (!valid) throw new InvalidDataException($"{name} {scenario}: {result}");
            }
            Record(ctor, scenario);
            Record(getter, scenario);
        }

        var extensions = assembly.GetType("CefSharp.Internals.TaskTimeoutExtensions", true)!;
        foreach (var method in extensions.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            var wait = method.MakeGenericMethod(typeof(int));
            var parameters = wait.GetParameters();
            foreach (var scenario in new[] { "result", "fault", "cancel", "timeout", "token" })
            {
                if (scenario == "timeout" && !parameters.Any(p => p.ParameterType == typeof(TimeSpan) || p.ParameterType == typeof(int))) continue;
                if (scenario == "token" && !parameters.Any(p => p.ParameterType == typeof(CancellationToken))) continue;
                using var stop = new CancellationTokenSource();
                var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                object Input(ParameterInfo p)
                {
                    if (p.ParameterType == typeof(CancellationToken)) return stop.Token;
                    int ms = scenario == "timeout" ? 20 : 5000;
                    if (p.ParameterType == typeof(TimeSpan)) return TimeSpan.FromMilliseconds(ms);
                    if (p.ParameterType == typeof(int)) return ms;
                    return source.Task;
                }
                var task = (Task<int>)wait.Invoke(null, parameters.Select(Input).ToArray())!;
                if (scenario == "result") source.SetResult(42);
                if (scenario == "fault") source.SetException(new FormatException("fixture"));
                if (scenario == "cancel") source.SetCanceled();
                if (scenario == "token") stop.Cancel();
                if (await Task.WhenAny(task, Task.Delay(3000)) != task) throw new InvalidDataException(method + scenario);
                try
                {
                    int result = await task;
                    if (scenario != "result" || result != 42) throw new InvalidDataException(method + scenario);
                }
                catch (FormatException ex) when (scenario == "fault" && ex.Message == "fixture") { }
                catch (TimeoutException) when (scenario == "timeout") { }
                catch (OperationCanceledException) when (scenario is "cancel" or "token") { }
                var status = task.Status;
                source.TrySetResult(13);
                if (task.Status != status) throw new InvalidDataException(scenario);
                Record(method, scenario);
            }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
    }
}
