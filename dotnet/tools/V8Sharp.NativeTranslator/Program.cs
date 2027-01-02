using V8Sharp.NativeTranslator;

string dotnet = Path.GetFullPath(args.Length > 1 ? args[1] : ".");
var engine = new Engine(dotnet, args.FirstOrDefault() == "tests" ? args[3] : null);
switch (args.FirstOrDefault())
{
    case "census": Census.Run(engine); return 0;
    case "roots": RootCensus.Run(engine); return 0;
    case "check": Check.Run(engine, args.Length > 2 ? args[2] : null); return 0;
    case "tests": return Check.Tests(engine, args[2], args[3]);
    default: Console.Error.WriteLine("usage: V8Sharp.NativeTranslator census|check|tests [dotnet directory] [output directory] [test project]"); return 1;
}
