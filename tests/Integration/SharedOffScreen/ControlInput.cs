using CefSharp;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal static partial class ControlProbe
    {
        private static async Task InputAsync(IWebBrowser view, List<string> results)
        {
            var host = view.GetBrowser().GetHost();
            var ready = await view.EvaluateScriptAsync("""
                document.body.innerHTML='<input style="width:180px;height:50px">';
                window.field=document.querySelector('input');
                window.inputLog=[];
                for(const type of ['keydown','keyup','compositionstart','compositionend'])
                    field.addEventListener(type,e=>inputLog.push(type));
                field.focus(); document.activeElement===field
                """);
            Require(ready.Result is true, "editor focus");
            async Task Expect(string expression, string expected)
            {
                for (int i = 0; ; i++)
                {
                    var result = await view.EvaluateScriptAsync(expression);
                    if (result.Success && Equals(result.Result, expected)) return;
                    if (i == 100) throw new TimeoutException($"{view.GetType()} {expression}: expected {expected}, saw {result.Result} {result.Message}");
                    await Task.Delay(25);
                }
            }

            bool focused = view.Focus();
            Require(focused == (view is not CefSharp.OffScreen.ChromiumWebBrowser), "control focus " + view.GetType());
            // A focused WinForms HWND keeps native focus until another window takes it.
            host.SetFocus(false);
            await Expect("String(document.hasFocus())", host.WindowRenderingDisabled ? "false" : "true");
            host.SetFocus(true);
            await Expect("String(document.hasFocus())", "true");
            host.SendFocusEvent(false);
            await Expect("String(document.hasFocus())", host.WindowRenderingDisabled ? "false" : "true");
            host.SendFocusEvent(true);
            await Expect("String(document.hasFocus())", "true");
            await view.EvaluateScriptAsync("field.focus();true");
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    host.SendKeyEvent(-1, 'x', 0);
                    throw new InvalidOperationException("Accepted an unknown keyboard message");
                }
                catch (PlatformNotSupportedException) { }
            }
            host.SendKeyEvent(0x100, 'A', 0x1e0001);
            host.SendKeyEvent(0x102, 'a', 0x1e0001);
            host.SendKeyEvent(0x101, 'A', unchecked((int)0xc01e0001));
            const string state = "[field.value,field.selectionStart,field.selectionEnd,...inputLog].join(',')";
            await Expect(state, "a,1,1,keydown,keyup");
            host.SendKeyEvent(new KeyEvent { Type = KeyEventType.Char, WindowsKeyCode = 'b' });
            await Expect(state, "ab,2,2,keydown,keyup");
            results.Add("control.focus");
            results.Add("input.messages");
            results.Add("input.keyEvent");
        }
    }
}
