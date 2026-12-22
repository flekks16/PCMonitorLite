# Third-party notices

This file identifies third-party components included in the current Windows x64 publish output. License texts and upstream notices are copied into the adjacent `LICENSES/` directory and into the publish folder by the project file.

This inventory is tied to the currently pinned package versions. Re-check it whenever direct or transitive dependencies change.

## Mozilla Public License 2.0

The following bundled dependencies are distributed under MPL-2.0:

- `LibreHardwareMonitorLib` 0.9.6 — https://www.nuget.org/packages/LibreHardwareMonitorLib/0.9.6
- `DiskInfoToolkit` 1.1.2 — https://www.nuget.org/packages/DiskInfoToolkit/1.1.2
- `RAMSPDToolkit-NDD` 1.4.2 — https://www.nuget.org/packages/RAMSPDToolkit-NDD/1.4.2

License text: [LICENSES/MPL-2.0.txt](LICENSES/MPL-2.0.txt).

## Apache License 2.0

The following bundled dependencies are distributed under Apache-2.0:

- `HidSharp` 2.6.4 — Copyright 2010–2013, 2017 James F. Bellinger.
- `SQLitePCLRaw` `bundle_e_sqlite3`, provider, and core packages 2.1.14.

License text: [LICENSES/Apache-2.0.txt](LICENSES/Apache-2.0.txt).

The SQLitePCLRaw upstream attribution and SQLite public-domain dedication are reproduced in [LICENSES/SQLitePCLRaw-NOTICE.txt](LICENSES/SQLitePCLRaw-NOTICE.txt).

## MIT License

The following packages are distributed under the MIT License:

- `Microsoft.Data.Sqlite` and `Microsoft.Data.Sqlite.Core` 10.0.16.
- `Microsoft.Win32.Registry` 5.0.0.
- `System.IO.FileSystem.AccessControl` 5.0.0.
- `System.IO.Ports` 10.0.3.
- `System.Management` 10.0.2.
- `System.Threading.AccessControl` 10.0.3.
- Microsoft .NET 10 runtime components.

License text: [LICENSES/MIT.txt](LICENSES/MIT.txt).

## Mono.Posix.NETStandard

`Mono.Posix.NETStandard` 1.0.0 uses the upstream Mono project license bundle. The upstream license file is reproduced in [LICENSES/Mono-LICENSE.txt](LICENSES/Mono-LICENSE.txt); it contains the applicable Mono/MIT and third-party component notices.

## .NET runtime notices

The application is published self-contained with the Microsoft .NET 10 runtime. The upstream runtime third-party notices are reproduced in [LICENSES/DOTNET-THIRD-PARTY-NOTICES.txt](LICENSES/DOTNET-THIRD-PARTY-NOTICES.txt).

## Build-only and test-only dependencies

- `Microsoft.Windows.CsWin32` is marked `PrivateAssets=all` in the upstream hardware-monitoring dependency and is not part of the published application.
- xUnit and test-project dependencies are used only by the test project and are not included in the application artifact.

## Project license

No project-wide license has been selected for PCMonitorLite/flekks. This third-party notice file does not grant rights to the project's own source code. No third-party source files have been modified in this repository.
