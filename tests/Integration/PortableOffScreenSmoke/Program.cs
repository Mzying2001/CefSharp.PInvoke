using System;
using System.Diagnostics;

int separator = Array.IndexOf(args, "--");
if (separator >= 0)
{
    args = args[(separator + 1)..];
}

if (args.Length != 2)
{
    throw new ArgumentException("Usage: PortableOffScreenSmoke <URL> <output directory>");
}

Trace.Listeners.Add(new TextWriterTraceListener(Console.Error));
Trace.AutoFlush = true;
return PortableBrowserFixture.Run(args[0], args[1], inspectProcesses: OperatingSystem.IsMacOS());
