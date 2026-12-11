# Third-party notices and dependency review

Direct NuGet dependencies are version-pinned in `Directory.Packages.props`. The Windows self-contained output also contains resolved transitive dependencies and the .NET runtime. The CI artifacts include a text notice and a SHA-256 manifest for the outer packages.

| Component | Pinned version | License / distribution note |
|---|---:|---|
| Microsoft.Data.Sqlite | 10.0.16 | MIT. It brings SQLitePCLRaw SQLite provider packages into the resolved dependency graph; NuGet currently identifies SQLitePCLRaw as Apache-2.0. |
| Microsoft.Extensions.Hosting | 10.0.16 | MIT. |
| Microsoft.Extensions.Hosting.WindowsServices | 10.0.16 | MIT. Used by the optional agent service; the desktop installer does not install that service. |
| .NET 10 runtime | Runner's .NET 10 servicing version | Included in self-contained publish. Microsoft runtime distribution notices are supplied by the publish output where applicable. |
| NSIS compiler | 3.13 | Build-only tool downloaded on a temporary runner and checksum-verified. The packaged installer uses the zlib compression module under the zlib/libpng license; it does not use bzip2 or LZMA compression modules. The notice is included in both app packages. |

For package licenses, consult the package metadata and upstream sources: [Microsoft.Data.Sqlite 10.0.16](https://www.nuget.org/packages/Microsoft.Data.Sqlite/10.0.16), [Microsoft.Extensions.Hosting 10.0.16](https://www.nuget.org/packages/Microsoft.Extensions.Hosting/10.0.16), [Microsoft.Extensions.Hosting.WindowsServices 10.0.16](https://www.nuget.org/packages/Microsoft.Extensions.Hosting.WindowsServices/10.0.16), [SQLitePCLRaw](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3), [.NET licensing and notices](https://dotnet.microsoft.com/en-us/dotnet), and the [NSIS license](https://nsis.sourceforge.io/License).

The package inventory is intentionally short because the project has three direct NuGet dependencies; the exact transitive graph is resolved by the pinned package versions at restore time and can change when those versions are updated. Review the full graph and its license metadata again before each release. No external package installer, updater, telemetry SDK, charting package, or device-specific vendor SDK is added by the release work.
