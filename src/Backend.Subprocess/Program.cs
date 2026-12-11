using Backend.Platform;
using System;

try
{
    int exitCode = WindowsCefProcess.ExecuteProcess();
    if (exitCode != WindowsCefProcess.BrowserProcess)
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
