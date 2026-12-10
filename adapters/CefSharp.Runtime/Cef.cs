namespace CefSharp.Core
{
    public static class Cef
    {
        public static string CefSharpVersion => typeof(Cef).Assembly.GetName().Version.ToString(3);
    }
}
