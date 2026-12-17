using System.Diagnostics;
using System.Text.Json;
using Il2Native.Compiler;
using Il2Native.Compiler.Resident;

// Run only on the homelab. No exports, external references or unreachable bodies.
// Both importers must discover the same complete set of methods.
internal static class ImportBaseline
{
    internal static void Run(string path)
    {
        var plans = new List<object>();
        foreach (int count in new[] { 1, 32 })
        {
            const int siblings = 100;
            List<byte> calls = [0x16];
            for (byte i = 2; i <= siblings + 1; i++) calls.AddRange([0x28,i,0,0,6,0x58]);
            calls.Add(0x2a);
            byte[] image = EntryImages.Build(0, false, maxStack: 8, instructions: [..calls],
                callees: Enumerable.Range(0, siblings).Select(i =>
                    new IntegerGraphChecks.Callee(0, [0x1f,(byte)i,0x17,0x58,0x2a])).ToArray());
            var images = Enumerable.Repeat(image, count).ToArray();
            PeBatch Batch() => PeBatch.Pack(images, 1152);
            void Legacy()
            {
                foreach (var bytes in images)
                {
                    using var stream = new MemoryStream(bytes, false);
                    using var modules = new AssemblySet(stream, []);
                    if (Import.Read(modules).Bodies.Length != siblings + 1) throw new Exception("Legacy method count");
                }
            }
            void Resident()
            {
                var rows = Batch().ExecuteScalar();
                for (int i = 0; i < count; i++)
                    if (rows.Closure[i * 8] != 0 || rows.Graph[(i + 1) * rows.GraphWidth - 1] != siblings + 1)
                        throw new Exception("Resident method count");
            }
            static double Time(Action run)
            {
                long start = Stopwatch.GetTimestamp();
                run();
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            var old = new List<double>();
            var current = new List<double>();
            Console.WriteLine($"Count {count} first ms legacy {Time(Legacy):F3} resident {Time(Resident):F3}");
            for (int i = 0; i < 25; i++)
            {
                if (i % 2 == 0) old.Add(Time(Legacy));
                current.Add(Time(Resident));
                if (i % 2 != 0) old.Add(Time(Legacy));
            }
            static double Median(List<double> times) => times.Skip(6).Order().ElementAt(9);
            Console.WriteLine($"Count {count} median ms legacy {Median(old):F3} resident {Median(current):F3}");
            var batch = Batch();
            var d = batch.Diagnostics;
            plans.Add(new { plan = new { program = batch.WebGpuProgram(), d.Count, d.WordCount, d.Result, d.Steps },
                arena = batch.Bytes.ToArray(), methods = siblings + 1 });
        }
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        File.WriteAllText(path, JsonSerializer.Serialize(plans, options));
    }
}
