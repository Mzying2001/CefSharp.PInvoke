using Backend.Ipc;
using Backend.Platform;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace BrowserLifecycle
{
    internal sealed class BindingFixture : ScriptBinding
    {
        internal ScriptCallback? Callback { get; private set; }
        internal override BindingSettings Settings => BindingSettings.Default;

        internal override object?[] Resolve(string url, List<string> names) =>
            new object[] { new object[] { "fixture", "1", new object[] { "remember" } } };

        internal override Task<object?> InvokeAsync(int browser, string frame, long target, string method, object?[] arguments)
        {
            if (target != 1 || method != "remember" || arguments is not [ScriptCallback callback])
            {
                throw new InvalidOperationException("Unexpected fixture invocation.");
            }
            Callback = callback;
            return Task.FromResult<object?>(browser);
        }

        internal override object CreateCallback(ScriptContext context, ScriptCallback callback) => callback;
        internal override void NotifyBound(List<Tuple<string, bool, bool>> objects) { }
        internal override void Retire(int browserId, string? frame) { }
    }
}
