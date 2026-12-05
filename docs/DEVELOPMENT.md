# Building and packaging

Use .NET 11 SDK targeting .NET 10, Visual Studio with Windows App SDK tools for Manager, and Inno Setup 7 for Windows installers. From solution root on Windows:

```powershell
dotnet restore ACTEVE.slnx --locked-mode
dotnet build EAN.Server/EAN.Server.csproj -c Release
dotnet build EAN.Client.Avalonia/EAN.Client.Avalonia.csproj -c Debug
dotnet build EAN.ServerManager/EAN.ServerManager.csproj -c Release -p:Platform=x64
```

Inspect lock changes before accepting them. Set local network configuration via environment variables (example values must be replaced):

```powershell
$env:Network__Type = 'alliance'
$env:Network__OrganizationId = 'REPLACE_WITH_POSITIVE_ID'
$env:Network__Name = 'Your test network'
dotnet dev-certs https --trust
dotnet run --project EAN.Server/EAN.Server.csproj --launch-profile https
```

The HTTPS profile uses the official public SSO ID. For forks change the matching ID and callback registration consistently. Use a disposable test database. Client connects to https://localhost:7127; in another terminal run `dotnet run --project EAN.Client.Avalonia/EAN.Client.Avalonia.csproj -c Debug`. Debug supports `-- --allow-multiple-instances` for test sessions. Never share test credentials or databases. Manager launch profile is `EAN.ServerManager (Unpackaged)`.

## Distribution

From ACTEVE-Beta-Packaging:

```powershell
.\Build-Beta.ps1 -SolutionRoot ".." -Target Client -ClientRuntime win-x64
.\Build-Beta.ps1 -SolutionRoot ".." -Target Client -ClientRuntime linux-x64
.\Build-Beta.ps1 -SolutionRoot ".." -Target Client -ClientRuntime linux-arm64
.\Build-Beta.ps1 -SolutionRoot ".." -Target ServerManager
.\Build-Beta.ps1 -SolutionRoot ".." -Target Server -ServerRuntime linux-x64 -ServerConfigReviewed
```

Only use the last flag after reviewing configuration. Native Linux build instructions are in ACTEVE-Beta-Packaging/README-Linux-Packaging.md. Verify checksums after all builds and inspect actual binary contents, notices, licence obligations and runtime dependencies before distribution. Do not assume the source licence clears third-party assets. .NET CLI optional telemetry can be disabled with `DOTNET_CLI_TELEMETRY_OPTOUT=1`; Avalonia build tooling has separate policies and opt-out eligibility. Test installed builds, not only development launches.
