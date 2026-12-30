# Third-party notices / 一緒に入っている部品

The CC Canary installer contains the components below. Their own terms apply to them, not the CC Canary license.
CC Canary のインストーラーには、次の部品が入っています。これらには、CC Canary の使用条件ではなく、それぞれの条件が適用されます。

| Component | License | Text in the `licenses` folder | Source |
|---|---|---|---|
| .NET 10 runtime and Microsoft.Extensions.* | MIT, with additional notices | `dotnet-runtime-LICENSE.txt`, `dotnet-runtime-THIRD-PARTY-NOTICES.txt` | https://github.com/dotnet/runtime |
| WPF, Windows Forms | MIT, with additional notices | `wpf-winforms-LICENSE.txt`, `wpf-THIRD-PARTY-NOTICES.txt`, `winforms-THIRD-PARTY-NOTICES.txt` | https://github.com/dotnet/wpf , https://github.com/dotnet/winforms |
| Microsoft.Diagnostics.Tracing.TraceEvent 4.0.2 | MIT (same text as the .NET runtime) | `dotnet-runtime-LICENSE.txt` | https://github.com/microsoft/perfview |
| Microsoft.Diagnostics.NETCore.Client | MIT (same text as the .NET runtime) | `dotnet-runtime-LICENSE.txt` | https://github.com/dotnet/diagnostics |
| coreclr.dll, Microsoft.DiaSymReader.Native.amd64.dll, PresentationNative_cor3.dll, vcruntime140_cor3.dll, wpfgfx_cor3.dll | Microsoft .NET Library License | `dotnet-library-LICENSE.txt` | https://github.com/dotnet/core/blob/main/license-information-windows.md |
| D3DCompiler_47_cor3.dll | Windows SDK License | https://learn.microsoft.com/legal/windows-sdk/license | (same page) |
| Inno Setup 6 (installer and uninstaller) | Inno Setup License | `InnoSetup-license.txt` | https://jrsoftware.org/isinfo.php |

The installer shows the CC Canary license and the Microsoft terms above and asks you to accept them.
インストーラーが、CC Canary の使用条件と、上の Microsoft の条件を出して、同意を確かめます。

The `licenses` folder is next to the application (`C:\Program Files\CC Canary\licenses`).
`licenses` は、アプリを入れたフォルダにあります。
