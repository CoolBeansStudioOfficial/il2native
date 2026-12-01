using System; using System.Runtime.CompilerServices;
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct V3 { public float X, Y, Z; public V3(float x, float y, float z) { X = x; Y = y; Z = z; }
  public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z); public static V3 operator *(V3 a, float k) => new(a.X * k, a.Y * k, a.Z * k);
  public float Dot(in V3 o) => X * o.X + Y * o.Y + Z * o.Z; public override string ToString() => $"({X},{Y},{Z})"; }
readonly struct Range2 { public readonly int Lo, Hi; public Range2(int l, int h) { Lo = l; Hi = h; } public int Len => Hi - Lo; }
ref struct Buf { public Span<int> S; public int N; public Buf(Span<int> s) { S = s; N = 0; } public void Add(int v) { S[N++] = v; } }
struct Mat { public V3 A, B, C; public V3 Mul(V3 v) => new(A.Dot(v), B.Dot(v), C.Dot(v)); }
class S { static void Swap<T>(ref T a, ref T b) where T : struct { var t = a; a = b; b = t; }
  static void Main() { var a = new V3(1, 2, 3); var b = new V3(4, 5, 6); Swap(ref a, ref b); var m = new Mat { A = a, B = b, C = a + b }; Console.WriteLine(m.Mul(a * 2f)); Span<int> st = stackalloc int[4]; var buf = new Buf(st); buf.Add(1); buf.Add(2); Console.WriteLine(buf.N + new Range2(1, 5).Len); } }
