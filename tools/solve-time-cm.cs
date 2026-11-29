// A program that reaches System.ComponentModel (tools/solve-time.sh): the type sets' time on a larger library surface than hello.
using System;
using System.ComponentModel;
class P
{
    class Item : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        int _v;
        public int V { get => _v; set { _v = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(V))); } }
    }
    static void Main()
    {
        var th = new System.Threading.Thread(() => { }); th.Start(); th.Join();
        var list = new BindingList<Item>();
        int n = 0;
        list.ListChanged += (s, e) => n++;
        var it = new Item();
        list.Add(it);
        it.V = 3;
        var conv = TypeDescriptor.GetConverter(typeof(int));
        Console.WriteLine(n + " " + conv.ConvertToString(42));
    }
}
