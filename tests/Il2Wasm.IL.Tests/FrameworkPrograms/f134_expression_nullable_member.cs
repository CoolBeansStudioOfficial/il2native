// Compiled expression trees (the interpreter) reading Nullable members: a field, a virtual property, a property returning a nullable enum.
using System;
using System.Linq.Expressions;

public enum Code : long { High = 1L << 40 }
public class Model
{
    public int? Field;
    public int Plain;
    public string Text = "t";
    public long? Stored;
    public Code? Enum;
    public virtual long? Number => 0;
    public Code? EnumValue => Enum;
}
public sealed class Derived : Model { public override long? Number => Stored; }

static class Program
{
    static void T<R>(string name, Expression<Func<Model, R>> e, Model m)
    {
        try { var f = e.Compile(); Console.WriteLine(name + ": " + f(m)); }
        catch (Exception x) { Console.WriteLine(name + " threw " + x.GetType().Name); }
    }

    static void Main()
    {
        var model = new Derived();
        T("plain", v => v.Plain, model);
        T("text", v => v.Text, model);
        T("const", v => (int?)5, model);
        T("convert", v => (int?)v.Plain, model);
        T("hasvalue", v => v.Field.HasValue, model);
        T("field null", v => v.Field, model);
        model.Field = 42;
        T("field 42", v => v.Field, model);
        T("number", v => v.Number, model);
        model.Stored = 1L << 40;
        T("number set", v => v.Number, model);
        model.Enum = Code.High;
        T("enum", v => v.EnumValue, model);
        T("enum field", v => v.Enum, model);
    }
}
