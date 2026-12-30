using System.Collections;
using System.ComponentModel.Design;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

internal static class DesignerProbe
{
    internal static object Verify(Assembly controls, string server)
    {
        var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(Run(controls, server)); }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    }

    private static object Run(Assembly controls, string server)
    {
        var tools = Assembly.LoadFrom(server);
        var type = controls.GetType("CefSharp.WinForms.ChromiumWebBrowserDesigner", true)!;
        using var surface = new DesignSurface(typeof(Form));
        using var panel = new Panel();
        surface.ComponentContainer.Add(panel);
        using var designer = (IDesigner)Activator.CreateInstance(type)!;
        designer.Initialize(panel);

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var filter = type.GetMethod("PreFilterProperties", flags)!;
        string[] hidden = ["BackgroundImage", "BackgroundImageLayout", "Text", "Font", "ForeColor"];
        var properties = new Hashtable { ["Example"] = panel };
        foreach (var key in hidden) properties[key] = key;
        filter.Invoke(designer, [properties]);
        if (hidden.Any(properties.ContainsKey) || !ReferenceEquals(properties["Example"], panel))
            throw new InvalidDataException("Designer property filtering");

        var paint = type.GetMethod("OnPaintAdornments", flags)!;
        using var bitmap = new Bitmap(400, 128);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        var clip = new Rectangle(40, 16, 320, 96);
        using var args = new PaintEventArgs(graphics, clip);
        paint.Invoke(designer, [args]);
        int ink = 0, left = bitmap.Width, right = 0, top = bitmap.Height, bottom = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).ToArgb() == Color.White.ToArgb()) continue;
                if (!clip.Contains(x, y)) throw new InvalidDataException("Designer overdraw");
                ink++;
                left = Math.Min(x, left);
                right = Math.Max(x, right);
                top = Math.Min(y, top);
                bottom = Math.Max(y, bottom);
            }
        }
        if (ink < 100 || Math.Abs(left + right - bitmap.Width) > 12 || Math.Abs(top + bottom - bitmap.Height) > 12)
            throw new InvalidDataException($"Designer caption bounds {left},{top},{right},{bottom} ink={ink}");
        return new
        {
            server = tools.FullName,
            type = type.FullName,
            hidden,
            ink, left, top, right, bottom,
            methods = new MethodBase[] { type.GetConstructor(Type.EmptyTypes)!, filter, paint }
                .ToDictionary(m => m.Name, m => $"0x{m.MetadataToken:x8}")
        };
    }
}
