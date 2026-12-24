// Writes what the rules of a Canopy that is built read of its frames, which the next build puts into the compiler. tools/build-itself.ps1
// runs it: dotnet run tools/write-frames.cs -- <the built Canopy.Compiler.dll> <the file>
#:property PublishAot=false

using System.Reflection;

var compiler = Assembly.LoadFrom(Path.GetFullPath(args[0]));
var write = compiler.GetType("Canopy.Compiler.Rules.Frames", throwOnError: true)!.GetMethod("Write", BindingFlags.Public | BindingFlags.Static)!;
var bytes = (byte[])write.Invoke(null, null)!;
if (!File.Exists(args[1]) || !File.ReadAllBytes(args[1]).AsSpan().SequenceEqual(bytes)) File.WriteAllBytes(args[1], bytes);
Console.WriteLine($"Frames: {bytes.Length} bytes.");
