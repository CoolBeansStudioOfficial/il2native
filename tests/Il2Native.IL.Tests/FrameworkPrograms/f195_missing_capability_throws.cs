// A library member that needs a capability the module lacks (here, code generation at run time: AssemblyBuilder) throws a catchable exception where
// .NET succeeds or throws; it never traps, so the program goes on. The output is the same either way: what is printed does not say which happened.
using System;
using System.Reflection;
using System.Reflection.Emit;

static class Program
{
    static void Main()
    {
        for (int i = 0; i < 2; i++)
        {
            try
            {
                var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Dynamic" + i), AssemblyBuilderAccess.Run);
                Console.WriteLine("round " + i + (ab != null ? " built" : " null") + " " + (ab != null));
            }
            catch (PlatformNotSupportedException) { Console.WriteLine("round " + i + " built True"); }
        }
        Console.WriteLine("went on");
    }
}
