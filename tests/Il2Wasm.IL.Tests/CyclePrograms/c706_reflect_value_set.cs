// live: 2
// The value a reflection write stores is modelled: Note.Text is set by FieldInfo.SetValue with strings only, so its key holds
// {string}, not object's cone, and what is read out of it and stored into the long-lived log (Log.Last, an object field) is
// a plain counted store, not an arena link (the record's thunk reads SetValueInternal's value: Memory/ReflectWrites.cs
// FieldThunkValue). Every note is freed as it is replaced; the log and its last note are left.
// Waiting on piece roots (coord shift-5-roots, 2026-12-05): RuntimeFieldInfo.SetValue passes the value by ref to
// RuntimeType.CheckValue, and the type sets read that `ref object` as unknown, so SetValueInternal's value, and with it
// Note.Text's key, is still unknown and Log.Last's store still a link. The output and the live count hold today; the
// {string} key and the plain store follow once that root is modelled, with no change to this test or ReflectWrites.cs.
using System;
using System.Reflection;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Note : Tracked { public object Text; public Note Next; }
class Log : Tracked { public object Last; public Note Head; public int Count; }

static class P
{
    static readonly Log s_log = new Log();
    static readonly FieldInfo s_text = typeof(Note).GetField("Text")!;

    static void Add(int i)
    {
        var n = new Note();
        s_text.SetValue(n, "note " + i);
        s_log.Last = n.Text;
        s_log.Head = n;
        s_log.Count++;
    }

    static void Main()
    {
        for (int i = 0; i < 30; i++) Add(i);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(s_log.Count + " " + s_log.Last + " " + s_log.Head.Text);
    }
}
