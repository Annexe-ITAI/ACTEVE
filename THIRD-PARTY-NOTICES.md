# Third-party notices and asset provenance

Copyright (C) 2026 ACTEVE Project. AGPL-3.0-only applies to project-owned source, not third-party components. This is an inventory and review record, not a substitute for the original licence and notice texts accompanying dependencies.

The maintainer identifies the ACTEVE logo/icon and notification sound as AI-generated and activity/navigation icons as created during ChatGPT development. Retain provenance records; verify the sound generator's terms and any third-party material. Windows template images require separate redistribution review. EVE portraits and affiliation logos are retrieved from CCP public services; CCP marks and data are not relicensed by ACTEVE. Review https://developers.eveonline.com/ and applicable CCP terms.

## Dependency families

Avalonia, SSH.NET and SkiaSharp have MIT-licensed upstream source; .NET/ASP.NET Core include MIT and third-party notices; SQLite is public domain with separate wrapper/native component terms. HarfBuzz, BouncyCastle, MicroCom, Tmds.DBus and Microsoft Windows App SDK/SDK tooling/WebView2 require exact package-level review. Native/runtime components may have additional obligations. Do not infer redistribution rights from a NuGet name alone.

Upstream starting points: https://github.com/AvaloniaUI/Avalonia ; https://github.com/sshnet/SSH.NET ; https://github.com/mono/SkiaSharp ; https://github.com/dotnet/runtime ; https://github.com/dotnet/aspnetcore ; https://www.sqlite.org/copyright.html ; https://github.com/ericsink/SQLitePCL.raw ; https://github.com/microsoft/WindowsAppSDK .

Before distributing binaries, collect exact licence and notice files from restored packages and self-contained runtime/native outputs, verify applicable redistribution conditions and include required texts and corresponding source where required. The following inventory is generated from the supplied lock files, not live licence metadata. Runtime packs and bundled native components may not appear in it.

### EAN.Client.Avalonia

| Package | Resolved version |
|---|---|
| [Avalonia](https://www.nuget.org/packages/Avalonia/12.2.0) | 12.2.0 |
| [Avalonia.Angle.Windows.Natives](https://www.nuget.org/packages/Avalonia.Angle.Windows.Natives/2.1.27548.20260419) | 2.1.27548.20260419 |
| [Avalonia.BuildServices](https://www.nuget.org/packages/Avalonia.BuildServices/12.0.0) | 12.0.0 |
| [Avalonia.Desktop](https://www.nuget.org/packages/Avalonia.Desktop/12.2.0) | 12.2.0 |
| [Avalonia.FreeDesktop](https://www.nuget.org/packages/Avalonia.FreeDesktop/12.2.0) | 12.2.0 |
| [Avalonia.FreeDesktop.AtSpi](https://www.nuget.org/packages/Avalonia.FreeDesktop.AtSpi/12.2.0) | 12.2.0 |
| [Avalonia.HarfBuzz](https://www.nuget.org/packages/Avalonia.HarfBuzz/12.2.0) | 12.2.0 |
| [Avalonia.Native](https://www.nuget.org/packages/Avalonia.Native/12.2.0) | 12.2.0 |
| [Avalonia.Remote.Protocol](https://www.nuget.org/packages/Avalonia.Remote.Protocol/12.2.0) | 12.2.0 |
| [Avalonia.Skia](https://www.nuget.org/packages/Avalonia.Skia/12.2.0) | 12.2.0 |
| [Avalonia.Themes.Fluent](https://www.nuget.org/packages/Avalonia.Themes.Fluent/12.2.0) | 12.2.0 |
| [Avalonia.Win32](https://www.nuget.org/packages/Avalonia.Win32/12.2.0) | 12.2.0 |
| [Avalonia.X11](https://www.nuget.org/packages/Avalonia.X11/12.2.0) | 12.2.0 |
| [HarfBuzzSharp](https://www.nuget.org/packages/HarfBuzzSharp/8.3.1.3) | 8.3.1.3 |
| [HarfBuzzSharp.NativeAssets.Linux](https://www.nuget.org/packages/HarfBuzzSharp.NativeAssets.Linux/8.3.1.3) | 8.3.1.3 |
| [HarfBuzzSharp.NativeAssets.WebAssembly](https://www.nuget.org/packages/HarfBuzzSharp.NativeAssets.WebAssembly/8.3.1.3) | 8.3.1.3 |
| [HarfBuzzSharp.NativeAssets.Win32](https://www.nuget.org/packages/HarfBuzzSharp.NativeAssets.Win32/8.3.1.3) | 8.3.1.3 |
| [HarfBuzzSharp.NativeAssets.macOS](https://www.nuget.org/packages/HarfBuzzSharp.NativeAssets.macOS/8.3.1.3) | 8.3.1.3 |
| [MicroCom.Runtime](https://www.nuget.org/packages/MicroCom.Runtime/0.11.7) | 0.11.7 |
| [Microsoft.AspNetCore.Connections.Abstractions](https://www.nuget.org/packages/Microsoft.AspNetCore.Connections.Abstractions/10.0.15) | 10.0.15 |
| [Microsoft.AspNetCore.Http.Connections.Client](https://www.nuget.org/packages/Microsoft.AspNetCore.Http.Connections.Client/10.0.15) | 10.0.15 |
| [Microsoft.AspNetCore.Http.Connections.Common](https://www.nuget.org/packages/Microsoft.AspNetCore.Http.Connections.Common/10.0.15) | 10.0.15 |
| [Microsoft.AspNetCore.SignalR.Client](https://www.nuget.org/packages/Microsoft.AspNetCore.SignalR.Client/10.0.15) | 10.0.15 |
| [Microsoft.AspNetCore.SignalR.Client.Core](https://www.nuget.org/packages/Microsoft.AspNetCore.SignalR.Client.Core/10.0.15) | 10.0.15 |
| [Microsoft.AspNetCore.SignalR.Common](https://www.nuget.org/packages/Microsoft.AspNetCore.SignalR.Common/10.0.15) | 10.0.15 |
| [Microsoft.AspNetCore.SignalR.Protocols.Json](https://www.nuget.org/packages/Microsoft.AspNetCore.SignalR.Protocols.Json/10.0.15) | 10.0.15 |
| [Microsoft.Extensions.DependencyInjection](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection/10.0.15) | 10.0.15 |
| [Microsoft.Extensions.DependencyInjection.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection.Abstractions/10.0.15) | 10.0.15 |
| [Microsoft.Extensions.Features](https://www.nuget.org/packages/Microsoft.Extensions.Features/10.0.15) | 10.0.15 |
| [Microsoft.Extensions.Logging](https://www.nuget.org/packages/Microsoft.Extensions.Logging/10.0.15) | 10.0.15 |
| [Microsoft.Extensions.Logging.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions/10.0.15) | 10.0.15 |
| [Microsoft.Extensions.Options](https://www.nuget.org/packages/Microsoft.Extensions.Options/10.0.15) | 10.0.15 |
| [Microsoft.Extensions.Primitives](https://www.nuget.org/packages/Microsoft.Extensions.Primitives/10.0.15) | 10.0.15 |
| [SkiaSharp](https://www.nuget.org/packages/SkiaSharp/3.119.4) | 3.119.4 |
| [SkiaSharp.NativeAssets.Linux](https://www.nuget.org/packages/SkiaSharp.NativeAssets.Linux/3.119.4) | 3.119.4 |
| [SkiaSharp.NativeAssets.WebAssembly](https://www.nuget.org/packages/SkiaSharp.NativeAssets.WebAssembly/3.119.4) | 3.119.4 |
| [SkiaSharp.NativeAssets.Win32](https://www.nuget.org/packages/SkiaSharp.NativeAssets.Win32/3.119.4) | 3.119.4 |
| [SkiaSharp.NativeAssets.macOS](https://www.nuget.org/packages/SkiaSharp.NativeAssets.macOS/3.119.4) | 3.119.4 |
| [Tmds.DBus.Protocol](https://www.nuget.org/packages/Tmds.DBus.Protocol/0.94.1) | 0.94.1 |

### EAN.Server

| Package | Resolved version |
|---|---|
| [Microsoft.Data.Sqlite](https://www.nuget.org/packages/Microsoft.Data.Sqlite/10.0.15) | 10.0.15 |
| [Microsoft.Data.Sqlite.Core](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/10.0.15) | 10.0.15 |
| [SQLitePCLRaw.bundle_e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/2.1.13) | 2.1.13 |
| [SQLitePCLRaw.core](https://www.nuget.org/packages/SQLitePCLRaw.core/2.1.13) | 2.1.13 |
| [SQLitePCLRaw.lib.e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.lib.e_sqlite3/2.1.13) | 2.1.13 |
| [SQLitePCLRaw.provider.e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.provider.e_sqlite3/2.1.13) | 2.1.13 |

### EAN.ServerManager

| Package | Resolved version |
|---|---|
| [BouncyCastle.Cryptography](https://www.nuget.org/packages/BouncyCastle.Cryptography/2.7.0) | 2.7.0 |
| [Microsoft.Extensions.DependencyInjection.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection.Abstractions/8.0.2) | 8.0.2 |
| [Microsoft.Extensions.Logging.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions/8.0.3) | 8.0.3 |
| [Microsoft.Web.WebView2](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.3719.77) | 1.0.3719.77 |
| [Microsoft.Windows.AI.MachineLearning](https://www.nuget.org/packages/Microsoft.Windows.AI.MachineLearning/2.5.96) | 2.5.96 |
| [Microsoft.Windows.SDK.BuildTools](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools/10.0.28000.3231) | 10.0.28000.3231 |
| [Microsoft.Windows.SDK.BuildTools.MSIX](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools.MSIX/1.7.251221100) | 1.7.251221100 |
| [Microsoft.Windows.SDK.BuildTools.WinApp](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools.WinApp/0.8.0) | 0.8.0 |
| [Microsoft.WindowsAppSDK](https://www.nuget.org/packages/Microsoft.WindowsAppSDK/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.AI](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.AI/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.Base](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.Base/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.DWrite](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.DWrite/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.Foundation](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.Foundation/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.InteractiveExperiences](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.InteractiveExperiences/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.ML](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.ML/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.Runtime](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.Runtime/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.Search](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.Search/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.Widgets](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.Widgets/2.7.0) | 2.7.0 |
| [Microsoft.WindowsAppSDK.WinUI](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.WinUI/2.7.0) | 2.7.0 |
| [SSH.NET](https://www.nuget.org/packages/SSH.NET/2026.0.1) | 2026.0.1 |
| [System.Numerics.Tensors](https://www.nuget.org/packages/System.Numerics.Tensors/9.0.0) | 9.0.0 |
