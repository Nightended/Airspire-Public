# M2.7 Windows dependency audit

Run `dotnet Audit.dll <directory-containing-sts2.dll> --routes` locally to emit JSON candidate call paths from NGame and NMainMenu constructors and tree hooks to the platform targets selected by the site audit. Keep the output private. The scan reads IL without loading the game. Each root gets one shortest witness per external member name, including the caller token and IL offset.

Edges include same-module method definitions referenced by call, callvirt and newobj, plus async MoveNext matched by AsyncStateMachineAttribute. This misses runtime dispatch, delegates, reflection, implicit type initialization and generic type specifications. Conditional branches are included regardless of device settings. A path does not prove execution and a missing path does not prove independence.

For the pinned v0.115.0 input, NGame._EnterTree reaches SteamInitializer through GameStartupWrapper and InitializePlatform. NMainMenu._Ready can reach SteamRemoteStorage through SaveManager.Instance and ConstructDefault. Check platform initialization and save isolation before attempting these hooks on device.

Run locally from the repository root with the .NET 7 SDK and Python 3.11+. The optional second input is the unsigned joint probe IPA. No iPad installation or sign-in is required.

```powershell
dotnet build DependencyAudit/Audit.csproj -c Release --configfile InterpreterProbe/NuGet.Config
python -B audit_dependencies.py "D:\Games\Slay the Spire 2" "D:\Builds\AirspireLab.ipa"
python -B -m unittest test_dependencies
```

The helper uses PEReader and System.Reflection.Metadata on the top-level Windows DLLs. It never loads assemblies into the execution context. The Python tool walks application references starting at sts2, identifies framework files from the Windows runtime pack in the dependency manifest and checks registered PCK extension descriptors. Only the PCK directory, extension registry and descriptors are read. Keep the output local.

- TypeRef counts measure metadata rows with a direct AssemblyRef scope. P/Invoke counts measure declarations. Neither establishes runtime reachability.
- Version differences are review items. This inventory compares simple names and assembly versions, without simulating loader policy or resolving dynamically constructed names.
- A registered iOS library key does not prove that the binary is present, licensed or compatible.
- The IPA comparison checks filenames at the Mono bundle root. It cannot verify embedded framework functionality, retained members, ABI compatibility, ownership or device execution. No game files are copied or packaged.

### Focused IL inventory

Run `dotnet DependencyAudit/bin/Release/net7.0/Audit.dll "<game-data-directory>" --sites`.
Keep the JSON local. Rows include caller token, IL byte offset, target version
and raw ECMA-335 member signature. The filter covers the six Build 6.1 framework
file gaps and selected platform references in sts2. Only MemberRef operands with
direct TypeRef and AssemblyRef are included, also behind MethodSpec. Generic
TypeSpec parents, reflection and startup reachability are unresolved. Counts
include field and token operands.
