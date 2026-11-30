// Array.SetValue between an enum and its underlying type: an enum goes into its underlying type's array (and wraps into a wider one),
// but a plain number does not go into an enum's array (InvalidCastException), nor another enum.
using System;

public enum Shade { None, Light, Dark }
public enum Tone { A, B }
public enum Wide : long { X = 1 }

static class Program
{
    static void Try(string name, Action a)
    {
        try { a(); Console.WriteLine(name + " ok"); }
        catch (Exception e) { Console.WriteLine(name + " " + e.GetType().Name); }
    }

    static void Main()
    {
        Try("int into Shade[]", () => { Array a = new Shade[1]; a.SetValue(1, 0); });
        Try("Shade into Shade[]", () => { Array a = new Shade[1]; a.SetValue(Shade.Dark, 0); Console.WriteLine(a.GetValue(0)); });
        Try("Shade into int[]", () => { Array a = new int[1]; a.SetValue(Shade.Dark, 0); Console.WriteLine(a.GetValue(0)); });
        Try("Tone into Shade[]", () => { Array a = new Shade[1]; a.SetValue(Tone.B, 0); });
        Try("long into Shade[]", () => { Array a = new Shade[1]; a.SetValue(1L, 0); });
        Try("short into Shade[]", () => { Array a = new Shade[1]; a.SetValue((short)1, 0); });
        Try("int into Wide[]", () => { Array a = new Wide[1]; a.SetValue(1, 0); });
        Try("Shade into long[]", () => { Array a = new long[1]; a.SetValue(Shade.Light, 0); Console.WriteLine(a.GetValue(0)); });
        Try("null into Shade[]", () => { Array a = new Shade[1]; a.SetValue(null, 0); Console.WriteLine(a.GetValue(0)); });
    }
}
