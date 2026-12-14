# CefSharp.OffScreen

Built from CefSharp 158.0.70, commit `c04e1cc6e22d0b1f3890ddef6c4e367464351174`. The upstream BSD license is distributed as `CefSharp.OffScreen.LICENSE`. The .NET 8 build omits System.Drawing.Common bitmap conversion and screenshot helpers. It retains the upstream control, shared browser partial, CPU buffers and DevTools capture. The rendering edits validate pixel ranges, keep a managed copy of BGRA frames and account for device scale when converting view coordinates.
