# Third-party notices

Gothic Lockpicker itself is released under the MIT license (see `LICENSE`). The released package also contains the libraries
below. All of them may be used and redistributed free of charge; their full license texts are in the `licenses` folder.

CI compares the package names in the first table with the packages the app really uses.

## .NET libraries

| Packages | License | Text |
|---|---|---|
| .NET runtime and WPF (bundled, `Microsoft.NETCore.App`, `Microsoft.WindowsDesktop.App`) | MIT | `dotnet-runtime.txt`, `dotnet-runtime-third-party-notices.txt` (added to the released package) |
| `Microsoft.Extensions.*`, `System.Diagnostics.DiagnosticSource`, `System.Diagnostics.EventLog`, `System.IO.Pipelines`, `System.Text.Encodings.Web`, `System.Text.Json` | MIT | `dotnet-runtime.txt` |
| Windows SDK projections (`Microsoft.Windows.SDK.NET`) | [Microsoft Windows SDK license](https://aka.ms/WinSDKLicenseURL) | |
| `CommunityToolkit.Mvvm` | MIT | `communitytoolkit.mvvm.txt` |
| `H.NotifyIcon`, `H.NotifyIcon.Wpf`, `H.GeneratedIcons.System.Drawing` | MIT | `h.notifyicon.txt` |
| `Vortice.Direct3D11`, `Vortice.DirectX`, `Vortice.DXGI` | MIT | `vortice.windows.txt` |
| `Vortice.Mathematics` | MIT | `vortice.mathematics.txt` |
| `SharpGen.Runtime`, `SharpGen.Runtime.COM` | MIT | `sharpgentools.txt` |
| `Serilog`, `Serilog.Extensions.Hosting`, `Serilog.Extensions.Logging`, `Serilog.Sinks.File` | Apache-2.0 | `serilog.txt` |
| `OpenCvSharp4`, `OpenCvSharp4.runtime.win` | Apache-2.0 | `opencvsharp.txt` |

## Native code inside OpenCvSharpExtern.dll

| Component | License | Text |
|---|---|---|
| OpenCV 4.14.0 | Apache-2.0 | `opencv.txt` |
| OpenCV contrib modules 4.14.0 | Apache-2.0 | `opencv_contrib.txt` |
| Intel Integrated Performance Primitives 2026.0.0 | Intel Simplified Software License | `intel-ipp.txt` |
| Intel ITT API 3.25.4 | BSD-3-Clause (dual-licensed, BSD chosen) | `intel-ittapi.txt` |
| Protocol Buffers 3.19.1 | BSD-3-Clause | `protobuf.txt` |
| FlatBuffers 25.9.23 | Apache-2.0 | `flatbuffers.txt` |
| OpenEXR 2.3.0 | BSD-3-Clause | `openexr.txt` |
| OpenJPEG 2.5.3 | BSD-2-Clause | `openjpeg.txt` |
| libjpeg-turbo 3.1.3 | IJG and BSD-3-Clause | `libjpeg-turbo.txt` |
| libpng 1.6.55 | libpng license | `libpng.txt` |
| LibTIFF 4.7.1 | libtiff license | `libtiff.txt` |
| libwebp 1.6.0 | BSD-3-Clause | `libwebp.txt` |
| zlib 1.3.1 | zlib license | `zlib.txt` |
| quirc | ISC | `quirc.txt` |
| OpenCL headers | Khronos (MIT style) | `opencl-headers.txt` |

This software is based in part on the work of the Independent JPEG Group.

The OpenCvSharp package also offers a prebuilt FFmpeg library (LGPL). The app does not need it and the released package does
not contain it. Building `tools/GothicLockpicker.Lab` from source copies it to that tool's output folder.

## Game material

The images in `templates` and `testdata` show parts of the user interface of Gothic 1 Remake. They belong to the game's rights
holders, are included only so that the app can recognise the minigame, and are not covered by the MIT license.
