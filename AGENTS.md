# Repository Guidelines

## Project Structure & Module Organization
- Root contains the solution file `HokuyoUam05lpt301Prototype.slnx` and a single .NET console project in `HokuyoUam05lpt301Prototype/`.
- Core source files live beside the project file: `Program.cs` (entry point), `UamClient.cs` (TCP/SCIP protocol), `UamCodec.cs` (ASCII nibble + CRC utilities), and `UamFrame.cs` (parsed frame model).
- Build artifacts reside in `bin/` and `obj/`; keep them out of commits. Add new shared utilities to the project directory and update the `.csproj` as needed.

## Build, Test, and Development Commands
- `dotnet restore` — hydrate NuGet dependencies; rarely needed manually because `dotnet build` triggers it.
- `dotnet build HokuyoUam05lpt301Prototype/HokuyoUam05lpt301Prototype.csproj` — compile the console application.
- `dotnet run --project HokuyoUam05lpt301Prototype/HokuyoUam05lpt301Prototype.csproj -- --ip=192.168.0.10` — launch the Hokuyo telemetry test client; pass additional CLI flags such as `--handshake` or `--duration=10` when debugging sensor links.

## Coding Style & Naming Conventions
- Follow standard C#/.NET conventions: PascalCase for types and methods, camelCase for locals, and all-caps snake for constants (`STX`, `ETX`).
- Use `var` when the type is obvious from the right-hand side; otherwise be explicit for clarity.
- Keep code analyzers happy by maintaining nullable annotations and minimizing `!` suppressions. Wrap protocol quirks in well-named helpers (see `UamCodec`).
- Indentation is four spaces; tabs are discouraged. Keep files ASCII unless the sensor protocol demands otherwise.

## Testing Guidelines
- No automated tests exist yet. When adding functionality, prefer xUnit tests under `HokuyoUam05lpt301Prototype.Tests/` (create the project if needed) and wire it into the solution.
- Name test files `<Feature>Tests.cs` and use descriptive method names such as `ParseArFrame_ReturnsDistances()`.
- Ensure new parsing or networking logic is covered with deterministic fixtures or mocked streams before shipping.

## Commit & Pull Request Guidelines
- Commits should be small, focused, and written in the imperative mood (e.g., `Implement AR02 stream parser`).
- Reference related issues with `Fixes #ID` when closing bugs and include sensor setup notes or sample outputs in the body when relevant.
- Pull requests need a summary of changes, test evidence (`dotnet build`/`dotnet test` output), and any configuration caveats (e.g., required IP settings or safety warnings). Include screenshots or logs when troubleshooting hardware interactions.

## Sensor & Network Tips
- The console client assumes the UAM sensor is reachable at `192.168.0.10:10940` on a /24 LAN; adjust CLI options for alternate deployments.
- Before committing protocol changes, validate CRC handling with live data or captured frames to avoid breaking visualization agents downstream.
