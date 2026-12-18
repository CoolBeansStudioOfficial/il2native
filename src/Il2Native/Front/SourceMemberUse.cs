using System.Collections.Immutable;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Types;

/// <summary>A resolved call, construction, address use or static field use at its original instruction.</summary>
internal readonly record struct SourceMemberUse(int Offset, TypeSystemEntity Member)
{
    internal static ImmutableArray<SourceMemberUse> Read(EcmaMethod caller)
    {
        if (EcmaMethodIL.Create(caller) is not { } body) return [];
        var reader = new ILReader(body.GetILBytes());
        ImmutableArray<SourceMemberUse>.Builder? uses = null;
        while (reader.HasNext)
        {
            int offset = reader.Offset;
            var op = reader.ReadILOpcode();
            var isMethod = op is ILOpcode.call or ILOpcode.callvirt or ILOpcode.newobj or ILOpcode.ldftn or ILOpcode.ldvirtftn;
            var isField = op is ILOpcode.ldsfld or ILOpcode.stsfld or ILOpcode.ldsflda;
            if (!isMethod && !isField) { reader.Skip(op); continue; }
            var token = reader.ReadILToken();
            // Resolve through the body: it also knows the synthetic tokens in rewritten method IL.
            object? member;
            try { member = body.GetObject(token, NotFoundBehavior.ReturnNull); }
            catch (TypeSystemException) { continue; }
            catch (BadImageFormatException) { continue; }
            if (isMethod && member is MethodDesc method)
                (uses ??= ImmutableArray.CreateBuilder<SourceMemberUse>()).Add(new(offset, method.GetTypicalMethodDefinition()));
            if (isField && member is FieldDesc field)
                (uses ??= ImmutableArray.CreateBuilder<SourceMemberUse>()).Add(new(offset, field));
        }
        return uses?.ToImmutable() ?? [];
    }
}
