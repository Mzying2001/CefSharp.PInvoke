using Backend.Platform;
using System;

try
{
    int exitCode = CefProcess.ExecuteProcess(helper: true);
    if (exitCode != CefProcess.BrowserProcess)
    {
        return exitCode;
    }

    Console.Error.WriteLine("Backend.Subprocess must be launched by CEF with a subprocess role.");
    return 2;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}
