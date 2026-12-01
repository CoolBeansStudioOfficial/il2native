using System;
using System.ComponentModel;
using System.Data;
using System.IO;
using System.Linq;

public static class P
{
    public static int Main()
    {
        var set = new DataSet("Shop");
        var orders = new DataTable("Orders");
        orders.Columns.Add("Id", typeof(int));
        orders.MinimumCapacity = 10;
        set.Tables.Add(orders);
        var props = TypeDescriptor.GetProperties(orders);
        Console.WriteLine("table props " + props.Count + " " + (props["MinimumCapacity"] != null));
        var schema = set.GetXmlSchema();
        Console.WriteLine(schema.Contains("msdata:MinimumCapacity=\"10\"", StringComparison.Ordinal));
        return 0;
    }
}
