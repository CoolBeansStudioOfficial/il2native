.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly sp { }
.class public abstract sealed P extends [System.Runtime]System.Object
{
  .method static void Report<T>(valuetype [System.Runtime]System.ReadOnlySpan`1<!!T>& s)
  {
    .param [1]
    .custom instance void [System.Runtime]System.Runtime.CompilerServices.IsReadOnlyAttribute::.ctor() = ( 01 00 00 00 )
    ldarg.0 call instance int32 valuetype [System.Runtime]System.ReadOnlySpan`1<!!T>::get_Length() call void [System.Console]System.Console::WriteLine(int32)
    ret
  }
  .method static void Main()
  {
    .entrypoint
    .maxstack 8
    .locals init (valuetype [System.Runtime]System.ReadOnlySpan`1<int32> V_0, valuetype [System.Runtime]System.ReadOnlySpan`1<int32> V_1,
                  valuetype [System.Runtime]System.ReadOnlySpan`1<int32> V_2, valuetype [System.Runtime]System.ReadOnlySpan`1<int32> V_3,
                  int32 V_4, int32[] V_5, valuetype [System.Runtime]System.Span`1<int32> V_6, valuetype [System.Runtime]System.Span`1<int32> V_7)
    ldloca.s V_0 ldc.i4.3 newarr int32 dup ldc.i4.0 ldc.i4.1 stelem.i4 dup ldc.i4.1 ldc.i4.2 stelem.i4 dup ldc.i4.2 ldc.i4.3 stelem.i4
    call instance void valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::.ctor(!0[])
    ldloca.s V_1 ldc.i4.2 newarr int32 dup ldc.i4.0 ldc.i4.4 stelem.i4 dup ldc.i4.1 ldc.i4.5 stelem.i4
    call instance void valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::.ctor(!0[])
    ldloca.s V_0 call void P::Report<int32>(valuetype [System.Runtime]System.ReadOnlySpan`1<!!0>&)
    ldloca.s V_1 call void P::Report<int32>(valuetype [System.Runtime]System.ReadOnlySpan`1<!!0>&)
    ldloc.0 stloc.2
    ldloc.1 stloc.3
    ldc.i4.0 stloc.s V_4
    ldloca.s V_2 call instance int32 valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::get_Length()
    ldloca.s V_3 call instance int32 valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::get_Length()
    add newarr int32 stloc.s V_5
    ldloca.s V_2
    ldloc.s V_5
    newobj instance void valuetype [System.Runtime]System.Span`1<int32>::.ctor(!0[])
    stloc.s V_6
    ldloca.s V_6
    ldloc.s V_4
    ldloca.s V_2 call instance int32 valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::get_Length()
    call instance valuetype [System.Runtime]System.Span`1<!0> valuetype [System.Runtime]System.Span`1<int32>::Slice(int32, int32)
    call instance void valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::CopyTo(valuetype [System.Runtime]System.Span`1<!0>)
    ldloc.s V_4 ldloca.s V_2 call instance int32 valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::get_Length() add stloc.s V_4
    ldloca.s V_3
    ldloc.s V_5
    newobj instance void valuetype [System.Runtime]System.Span`1<int32>::.ctor(!0[])
    stloc.s V_7
    ldloca.s V_7
    ldloc.s V_4
    ldloca.s V_3 call instance int32 valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::get_Length()
    call instance valuetype [System.Runtime]System.Span`1<!0> valuetype [System.Runtime]System.Span`1<int32>::Slice(int32, int32)
    call instance void valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::CopyTo(valuetype [System.Runtime]System.Span`1<!0>)
    ldloc.s V_4 ldloca.s V_3 call instance int32 valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::get_Length() add stloc.s V_4
    ldloc.s V_5
    call valuetype [System.Runtime]System.ReadOnlySpan`1<!0> valuetype [System.Runtime]System.ReadOnlySpan`1<int32>::op_Implicit(!0[])
    stloc.3
    ldloca.s V_3 call void P::Report<int32>(valuetype [System.Runtime]System.ReadOnlySpan`1<!!0>&)
    ret
  }
}
