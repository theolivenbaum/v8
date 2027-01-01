using V8Sharp.NativeTranslator;

string dotnet = Path.GetFullPath(args.Length > 1 ? args[1] : ".");
var engine = new Engine(dotnet);
switch (args.FirstOrDefault())
{
    case "census": Census.Run(engine); return 0;
    default: Console.Error.WriteLine("usage: V8Sharp.NativeTranslator census [dotnet directory]"); return 1;
}
