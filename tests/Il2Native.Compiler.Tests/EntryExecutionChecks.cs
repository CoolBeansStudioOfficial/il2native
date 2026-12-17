using System.Runtime.Loader;
using Il2Native.Compiler.Resident;

internal static class EntryExecutionChecks
{
    internal static void Run()
    {
        // Execute only images created by the fixture builder. Never load arbitrary compiler input.
        foreach (var value in new[] { int.MinValue, -129, -128, -1, 0, 8, 9, 127, 128, int.MaxValue })
        {
            var image = EntryImages.Build(value, wideHeaps: value == 128);
            var context = new AssemblyLoadContext(null, isCollectible: true);
            try
            {
                using var stream = new MemoryStream(image, writable: false);
                var method = context.LoadFromStream(stream).EntryPoint ?? throw new Exception("Missing entry");
                if (method.Invoke(null, null) is not int expected || expected != value)
                    throw new Exception("Generated entry failed .NET execution");
                var batch = PeBatch.Pack([image]);
                var result = batch.ExecuteScalar();
                if (result.Diagnostics[0] != 0 || result.Ssa[1] != 1 || result.Ssa[2] != 1 ||
                    result.Ssa[5] != 2 || result.Ssa[6] != 0 || result.Ssa[3] != unchecked((uint)expected))
                    throw new Exception($"Decoded return value differs from .NET for {value}");
                // An otherwise identical body ending in a different instruction cannot
                // use the single-constant transfer, even when its first bytes match.
                image[checked((int)(result.Bodies[2] + result.Bodies[3] - 1))] = 0;
                var altered = PeBatch.Pack([image]).ExecuteScalar();
                if (altered.Bodies[6] != 0 || altered.Bodies[7] != 0)
                    throw new Exception("Missing ret accepted as a constant return");
            }
            finally { context.Unload(); }
        }
    }
}
