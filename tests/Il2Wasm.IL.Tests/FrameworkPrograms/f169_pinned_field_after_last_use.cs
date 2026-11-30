// A pointer into an object's field (fixed) keeps the object to the pointer's last use, though the object's last named use is
// before it: the method that takes the object is handed it (it stores it on one path), and frees it where its last use ends.
using System;

sealed class Box { public int A = 5, B = 7; public string? S; }

static unsafe class Program
{
    static Box? s_kept;

    static int Churn(int n)
    {
        int sum = 0;
        for (int i = 0; i < n; i++) { var t = new Box { A = i, B = i + 1 }; sum += t.A + t.B; }
        return sum;
    }

    static int Read(Box b, bool keep)
    {
        if (keep) { s_kept = b; return b.A; }
        fixed (int* p = &b.A)
        {
            int churn = Churn(50);
            return p[0] + p[1] + churn;
        }
    }

    static void Main()
    {
        int total = 0;
        for (int i = 0; i < 20; i++) total += Read(new Box { A = i, B = 2 * i, S = "x" + i }, i % 5 == 0);
        Console.WriteLine(total + " " + s_kept!.A);
    }
}
