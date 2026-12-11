using System;

if (args.Length != 2)
{
    throw new ArgumentException("Usage: PortableOffScreenSmoke <URL> <output directory>");
}

return PortableBrowserFixture.Run(args[0], args[1]);
