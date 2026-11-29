// Expression trees over reflected members (what Newtonsoft.Json's ExpressionReflectionDelegateFactory does): getters and
// setters of properties and fields, constructors, method calls, built from PropertyInfo, FieldInfo, ConstructorInfo and
// MethodInfo and compiled.
using System;
using System.Linq.Expressions;
using System.Reflection;

public sealed class Order { public int Id { get; set; } public string Customer { get; set; } public decimal Total; public Order() { } public Order(int id) { Id = id; } public string Label(string p) => p + Id; }

static class Program
{
    static void Main()
    {
        var t = typeof(Order);
        var o = Expression.Parameter(typeof(object), "o");
        var get = Expression.Lambda<Func<object, object>>(Expression.Convert(Expression.Property(Expression.Convert(o, t), t.GetProperty("Id")!), typeof(object)), o).Compile();
        var order = new Order { Id = 7, Customer = "Ada", Total = 2.5m };
        Console.WriteLine(get(order));
        var v = Expression.Parameter(typeof(object), "v");
        var set = Expression.Lambda<Action<object, object>>(Expression.Assign(Expression.Property(Expression.Convert(o, t), t.GetProperty("Customer")!), Expression.Convert(v, typeof(string))), o, v).Compile();
        set(order, "Bob");
        Console.WriteLine(order.Customer);
        var getField = Expression.Lambda<Func<object, object>>(Expression.Convert(Expression.Field(Expression.Convert(o, t), t.GetField("Total")!), typeof(object)), o).Compile();
        Console.WriteLine(getField(order));
        var create = Expression.Lambda<Func<object>>(Expression.Convert(Expression.New(t.GetConstructor(Type.EmptyTypes)!), typeof(object))).Compile();
        Console.WriteLine(create().GetType().Name);
        var create1 = Expression.Lambda<Func<object, object>>(Expression.Convert(Expression.New(t.GetConstructor(new[] { typeof(int) })!, Expression.Convert(o, typeof(int))), typeof(object)), o).Compile();
        Console.WriteLine(((Order)create1(5)).Id);
        var call = Expression.Lambda<Func<object, object, object>>(Expression.Convert(Expression.Call(Expression.Convert(o, t), t.GetMethod("Label")!, Expression.Convert(v, typeof(string))), typeof(object)), o, v).Compile();
        Console.WriteLine(call(order, "#"));
    }
}
