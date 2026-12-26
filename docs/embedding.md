# Embedding DiffWeave in another application

DiffWeave can run inside another Avalonia application instead of as its own process: the host loads `diffweave.dll`
and DiffWeave opens its windows in the host's application.

## Building the library

```sh
dotnet build src/DiffWeave.App -p:DiffWeaveAsLibrary=true            # add -c Release for a release build
```

The output is `artifacts/bin/DiffWeave.App/<configuration>_library/`:

| File | Content |
| --- | --- |
| `diffweave.dll` | The application as a class library (views, view models, embedding entry point). |
| `DiffWeave.Core.dll` | Diff, merge and plugin engine. |
| `DiffWeave.Extensibility.dll` | The plugin API. |

There is no executable and no copy of the Avalonia packages: the host provides them. The normal build
(`dotnet build src/DiffWeave.App`, output in `<configuration>/`) is unchanged and keeps producing the `diffweave`
executable; its `diffweave.dll` has the same entry point.

## Requirements on the host

* The same Avalonia major/minor version as DiffWeave (see `Directory.Packages.props`), the Fluent theme, and
  `CommunityToolkit.Mvvm`.
* The three assemblies in one folder. When that folder is not the host's application folder, the host must resolve
  `DiffWeave.Core` and `DiffWeave.Extensibility` from it (`AssemblyLoadContext.Default.Resolving`). Load them into the
  default load context: plugins share these two assemblies with the host.

## Entry point

`DiffWeave.App.Embedding.DiffWeaveHost` is designed to be called by reflection, so the host needs no compile-time
reference:

```csharp
Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(pathToDiffweaveDll);
Type host = assembly.GetType("DiffWeave.App.Embedding.DiffWeaveHost", throwOnError: true)!;
var run = host.GetMethod("RunAsync", [typeof(string[])])!.CreateDelegate<Func<string[], Task<int>>>();

int exitCode = await run(["-m", "--L1", "base", "--L2", "ours", "--L3", "theirs", "-o", merged, baseFile, ours, theirs]);
```

| Member | Meaning |
| --- | --- |
| `Task<int> RunAsync(string[] args)` | Runs DiffWeave with the arguments of its command line (see the README). Call it on the UI thread. The task completes when the window is closed, with the exit code the executable would return: `0` merge resolved and saved (or comparison closed), `1` cancelled / unresolved / not saved. `--auto` merges without a window when nothing remains unresolved. Throws `ArgumentException` for an invalid command line. |
| `string Version` | "diffweave x.y.z". |
| `int HostApiVersion` | Raised when this contract changes incompatibly. |

## Differences from the stand-alone application

* The theme (light/dark) is the host's; *View > Theme* has no effect. The colour palette setting still applies.
* DiffWeave's palette resources (all keys start with `DW.`) are merged into the host application's resources;
  its styles are added to DiffWeave's own windows only.
* The host's Fluent theme density is used (the stand-alone application uses the compact density).
* Settings and user plugins are shared with the stand-alone application (`~/.config/diffweave`, `%APPDATA%\diffweave`).
  The application plugin folder is `plugins` next to `diffweave.dll`.
