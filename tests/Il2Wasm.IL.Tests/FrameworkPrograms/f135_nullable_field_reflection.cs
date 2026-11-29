// FieldInfo.GetValue / SetValue of Nullable<T> fields (what the expression interpreter does for a member of a nullable type):
// a null field is a null object, a value one is the boxed T.
using System;
using System.Reflection;

public enum Code : long { High = 1L << 40 }
public class Model
{
    public int? Field;
    public long? Stored;
    public Code? Enum;
    public static int? Shared;
}

static class Program
{
    static void Main()
    {
        var model = new Model();
        var f = typeof(Model).GetField("Field");
        var s = typeof(Model).GetField("Stored");
        var e = typeof(Model).GetField("Enum");
        Console.WriteLine(f.GetValue(model) == null);
        model.Field = 42; model.Stored = 1L << 40; model.Enum = Code.High;
        Console.WriteLine(f.GetValue(model));
        Console.WriteLine(f.GetValue(model).GetType());
        Console.WriteLine(s.GetValue(model));
        Console.WriteLine(e.GetValue(model));
        Console.WriteLine(e.GetValue(model).GetType());
        f.SetValue(model, 7); Console.WriteLine(model.Field);
        f.SetValue(model, null); Console.WriteLine(model.Field.HasValue);
        e.SetValue(model, Code.High); Console.WriteLine(model.Enum);
        typeof(Model).GetField("Shared").SetValue(null, 5); Console.WriteLine(Model.Shared);
        Console.WriteLine(typeof(Model).GetField("Shared").GetValue(null));
    }
}
