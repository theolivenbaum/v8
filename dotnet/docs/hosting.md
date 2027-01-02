# Running JavaScript from C#

`V8Sharp.Hosting` (`src/V8Sharp/Hosting`) is the API for programs that embed the engine. The same code runs on both
engines (see `native-heap-plan.md`).

```csharp
using V8Sharp.Hosting;

using var engine = new ScriptEngine();
ScriptContext context = engine.Context;

context.Global["log"] = context.CreateFunction("log", (_, args) => { Console.WriteLine(string.Join(' ', args.AsEnumerable())); return null; });
engine.Evaluate("function greet(who) { log('Hello', who.name); return who.name.length; }", "greet.js");

ScriptValue who = context.CreateObject();
who["name"] = "world";
double length = context.Global.InvokeMethod("greet", who).AsNumber();
```

- **Choosing the engine.** Reference `$(V8SharpEngineProject)`: it is the native engine, or the managed one with
  `-p:V8SharpEngine=managed` (see `Directory.Build.props`). A program is built for one of them.
  `tools/V8Sharp.Bench/V8Sharp.Bench.csproj` is an example.
- **Values.** `ScriptValue` is a handle: the JavaScript value lives as long as the handle does. Engine types (`JSValue`,
  `JSObject`) are not for hosts. On the native heap the collector can't see one that only host memory holds.
- **Disposing.** `ScriptEngine.Dispose` gives back the engine's memory. An engine that is not disposed keeps it.
- **Exceptions.** A script's exception arrives as a `ScriptException` with the thrown value, the position and the stack. A .NET
  exception from a host function becomes an `Error` in JavaScript, and the `InnerException` if no script catches it.
- **Time limits.** `engine.Terminate()` from another thread stops the running script. The engine can be used afterwards.
- **Threads.** Calls from several threads wait for each other. For parallel work, use several engines.
- **Promises.** Their callbacks run when the outermost call into the engine returns. `TryGetPromiseResult` reads the result.

Not there yet: ES modules (the shell's loader, `src/V8Sharp.D8/ModuleLoader.cs`, is not part of the API), BigInt conversion,
unhandled promise rejections, and streaming or cached compilation.

## Publishing ahead of time for macOS on x64

Apple's linker can stop with `unaligned pointer(s) for architecture x86_64` when a program is published with `PublishAot` for
`osx-x64`. The pointer is in a packed structure of .NET's `libSystem.Net.Security.Native.a`, not in the engine, and whether it
is unaligned depends on the layout of the program. Adding this to the program's project avoids the format that needs the alignment:

```xml
<ItemGroup Condition="'$(RuntimeIdentifier)' == 'osx-x64'">
  <LinkerArg Include="-Wl,-no_fixup_chains" />
</ItemGroup>
```
