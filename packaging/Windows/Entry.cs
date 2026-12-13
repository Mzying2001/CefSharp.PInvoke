using System;
using System.IO;
using System.Threading;

namespace CefSharp
{
    public static class Entry
    {
        public static int Run(string executable)
        {
            var exit = 1;
            var thread = new Thread(() =>
            {
                try
                {
                    var args = Environment.GetCommandLineArgs();
                    var application = Path.ChangeExtension(executable, ".managed.exe");
                    var parameters = new string[args.Length - 1];
                    Array.Copy(args, 1, parameters, 0, parameters.Length);
                    exit = AppDomain.CurrentDomain.ExecuteAssembly(application, parameters);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return exit;
        }
    }
}
