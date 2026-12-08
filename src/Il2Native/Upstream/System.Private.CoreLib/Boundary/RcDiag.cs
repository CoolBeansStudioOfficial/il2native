// IL2NATIVE_RC_DIAG=1 (a diagnosis of the compiled compiler): retain_contents (MemberwiseClone) found a reference field that is not a
// pointer (unaligned or beyond 512 MB): the object's type, its count word and the header words, the field's offset and what it holds,
// and the words around the object, are written to stderr before the count is taken. A poisoned count word: the object was freed;
// a live count: its type's reference map is wrong.
using System;

namespace Il2Native.Runtime
{
    public static class RcDiag
    {
        public static void Report(int obj, int offset, int value)
        {
            int tid = Mem.LoadI32(obj + 4);
            var sb = new System.Text.StringBuilder();
            sb.Append("rc-diag: object 0x").Append(obj.ToString("x")).Append(" type id ").Append(tid).Append(' ');
            try { sb.Append(TypeInfo.FullName(tid)); } catch (Exception) { sb.Append("(no name)"); }
            sb.Append(" count word 0x").Append(Mem.LoadI32(obj).ToString("x")).Append(" word8 0x").Append(Mem.LoadI32(obj + 8).ToString("x"));
            sb.Append(" field offset ").Append(offset).Append(" holds 0x").Append(value.ToString("x")).Append(" size ").Append(TypeInfo.Size(tid)).AppendLine();
            sb.Append("  words:");
            for (int i = 0; i < 20; i++) sb.Append(' ').Append(Mem.LoadI32(obj + 4 * i).ToString("x"));
            string text = sb.ToString();
            Platform.Write(Rt.AddressOf(text) + 16, text.Length);
        }
    }
}
