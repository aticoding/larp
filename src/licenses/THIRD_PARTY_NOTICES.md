# Third-party notices

larp's own code is under the MIT license (`LICENSE` in the repository root). `larp.exe` also contains the parts below,
each under its own license. The full license texts are in this folder.

| Part | Files | Author | License | Source |
|---|---|---|---|---|
| winws | `winws.exe` | bol-van | MIT (`winws-MIT.txt`) | https://github.com/bol-van/zapret |
| WinDivert | `WinDivert.dll`, `WinDivert64.sys` | basil00 | LGPL v3 or GPL v2, at your choice (`WinDivert-LGPL3-GPL2.txt`) | https://github.com/basil00/WinDivert |
| Cygwin runtime | `cygwin1.dll` | Cygwin authors (Red Hat and others) | LGPL v3 (`cygwin-LGPL3.txt`; the GPL v3 it refers to is in `WinDivert-LGPL3-GPL2.txt`) | https://cygwin.com/git.html |
| dnscrypt-proxy | `dnscrypt-proxy.exe` | Frank Denis | ISC (`dnscrypt-proxy-ISC.txt`) | https://github.com/DNSCrypt/dnscrypt-proxy |
| WireGuard for Windows | `wireguard-amd64-1.1.1.msi` (the unchanged, signed installer; it contains the WireGuardNT driver, which its authors let anyone redistribute unchanged in their installer) | WireGuard LLC | MIT (`WireGuard-MIT.txt`) | https://www.wireguard.com/install/ |
| Geist Mono font | `src/web/geistmono.woff2` | The Geist Project Authors | SIL Open Font License 1.1 (`GeistMono-OFL.txt`) | https://github.com/vercel/geist-font |
| App icon, cat head | `src/app/larp.svg`, `src/app/larp.ico` | Rakib Shekh (UIX Icons, `cat`) | MIT (`UIX-Icons-MIT.txt`) | https://github.com/mdrakibshekh/uix-icons |
| App icon, cat eyes | `src/app/larp.svg`, `src/app/larp.ico` | nagoshiashumari (RPG Awesome, via SVG Repo icon 499063) | GPL, as listed by SVG Repo | https://www.svgrepo.com/svg/499063/cat |
| WebView2 SDK | `Microsoft.Web.WebView2.Core.dll`, `Microsoft.Web.WebView2.WinForms.dll`, `WebView2Loader.dll` (NuGet package `Microsoft.Web.WebView2` 1.0.4370.26) | Microsoft Corporation | BSD 3-Clause (`WebView2-BSD3.txt`) | https://www.nuget.org/packages/Microsoft.Web.WebView2 |

All parts are unchanged official binaries, checked against the SHA-256 sums in `src/winws`, `src/dnscrypt` and
`src/wireguard`:

- winws, WinDivert and Cygwin come from the official Windows bundle,
  https://github.com/bol-van/zapret-win-bundle, at commit `caf11b2d799325453e7eb9faa7217f771a268bfb`.
- dnscrypt-proxy comes from release 2.1.21 (`dnscrypt-proxy-win64-2.1.21.zip`).
- The WireGuard installer comes from https://download.wireguard.com/windows-client/.

`node scripts/fetch-parts.js` in `src/` downloads and checks them. The source code of WinDivert and Cygwin is at the
links in the table, as the LGPL requires.

`WinDivert64.sys` is signed by its publisher. larp does not change or re-sign it.
